// Asset-resolution guard (M4-DESIGN section 0, Security): a primary ArResolver derived from ArDefaultResolver that
// refuses UNC/SMB paths, device paths, file:// URLs with a host and every other URL scheme, so opening a document can
// never authenticate against a remote SMB server or fetch from the network. Assets on the same share as an open
// document's root layer stay allowed. Refusals are recorded and surfaced as stage warnings.
#include "internal.h"

#include <pxr/base/arch/demangle.h>
#include <pxr/base/arch/systemInfo.h>
#include <pxr/base/plug/registry.h>
#include <pxr/base/tf/fileUtils.h>
#include <pxr/base/tf/pathUtils.h>
#include <pxr/base/tf/stringUtils.h>
#include <pxr/usd/ar/defaultResolver.h>
#include <pxr/usd/ar/defaultResolverContext.h>
#include <pxr/usd/ar/defineResolver.h>
#include <pxr/usd/ar/packageUtils.h>
#include <pxr/usd/ar/resolvedPath.h>
#include <pxr/usd/ar/resolver.h>

#include <windows.h>
#include <winioctl.h>

#include <algorithm>
#include <set>

namespace pv3d
{
namespace
{
struct PolicyState
{
    std::mutex mutex;
    uint32_t flags = PV3D_POLICY_DEFAULT;
    std::vector<std::string> explicitRoots;            // normalized, trailing '\'
    std::map<std::string, int> automaticRoots;         // normalized share root -> open stage count
    std::vector<std::string> refused;                  // pending warnings
    std::set<std::string> refusedSeen;                 // de-duplication of pending warnings
};

PolicyState& Policy()
{
    static PolicyState* state = new PolicyState();
    return *state;
}

std::atomic<bool> guardActive{false};

std::string Lower(std::string text)
{
    std::transform(text.begin(), text.end(), text.begin(), [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
    return text;
}

/// The share root of the document the current thread works for (set by CurrentDocumentScope / SetCurrentDocument).
thread_local bool tlsHasDocument = false;
thread_local std::string tlsDocumentRoot;

/// Splits off a package member: "a.usdz[b/c.png]" -> "a.usdz". Only real package-relative paths ("...]") are split: a
/// lone '[' is an ordinary file name character, and everything after it still decides which file is opened.
std::string OuterPackagePath(const std::string& path)
{
    return ArIsPackageRelativePath(path) ? ArSplitPackageRelativePathOuter(path).first : path;
}

bool StartsWith(const std::string& text, const char* prefix)
{
    return text.rfind(prefix, 0) == 0;
}

bool HasDrive(const std::string& path)
{
    return path.size() >= 2 && std::isalpha(static_cast<unsigned char>(path[0])) && path[1] == ':';
}

/// True when any '\\'-separated segment is "..".
bool HasParentSegment(const std::string& path)
{
    size_t start = 0;
    while (start <= path.size())
    {
        size_t end = path.find('\\', start);
        end = end == std::string::npos ? path.size() : end;
        if (path.compare(start, end - start, "..") == 0)
        {
            return true;
        }
        start = end + 1;
    }
    return false;
}

/// True when the last segment is a bare DOS device name (con, nul, com1...).
bool IsDosDeviceName(const std::string& path)
{
    std::string name = path.substr(path.find_last_of("\\:") == std::string::npos ? 0 : path.find_last_of("\\:") + 1);
    while (!name.empty() && (name.back() == ' ' || name.back() == '.'))
    {
        name.pop_back();
    }
    static const std::set<std::string> fixed = {"con", "prn", "aux", "nul", "conin$", "conout$"};
    return fixed.count(name) != 0 ||
           (name.size() == 4 && (StartsWith(name, "com") || StartsWith(name, "lpt")) && std::isdigit(static_cast<unsigned char>(name[3])));
}

/// The path Win32 opens for `path` (GetFullPathNameW: a pure string operation, no file access); lower case, UTF-8. Empty
/// when Windows cannot parse it.
std::string Win32FullPath(const std::string& path)
{
    std::wstring wide;
    try
    {
        wide = PathFromUtf8(path).native();
    }
    catch (const Error&)
    {
        return {};
    }
    const DWORD needed = GetFullPathNameW(wide.c_str(), 0, nullptr, nullptr);
    if (needed == 0)
    {
        return {};
    }
    std::wstring full(needed, L'\0');
    const DWORD length = GetFullPathNameW(wide.c_str(), needed, full.data(), nullptr);
    if (length == 0 || length >= needed)
    {
        return {};
    }
    full.resize(length);
    return Lower(PathToUtf8(std::filesystem::path(full)));
}

enum class PathKind
{
    Empty,
    Local,       // drive path or relative path
    Unc,         // \\server\share\...
    Device,      // \\.\ or \\?\ (non drive, non UNC)
    Url,         // scheme://... other than local file URLs
};

struct Classified
{
    PathKind kind = PathKind::Empty;
    std::string normalized; // lower-case, backslashes, dot segments resolved (UNC and drive paths)
};

/// Normalizes "\\server\share\a\..\b" style paths: lower case, backslashes, "." and ".." resolved. Returns false when
/// ".." escapes the root (share or drive).
bool NormalizeRooted(const std::string& root, const std::string& rest, std::string& out)
{
    std::vector<std::string> parts;
    size_t start = 0;
    while (start <= rest.size())
    {
        size_t end = rest.find('\\', start);
        if (end == std::string::npos)
        {
            end = rest.size();
        }
        const std::string part = rest.substr(start, end - start);
        if (part == "..")
        {
            if (parts.empty())
            {
                return false;
            }
            parts.pop_back();
        }
        else if (!part.empty() && part != ".")
        {
            parts.push_back(part);
        }
        start = end + 1;
    }
    out = root;
    for (size_t i = 0; i < parts.size(); ++i)
    {
        out += parts[i];
        if (i + 1 < parts.size())
        {
            out += '\\';
        }
    }
    return true;
}

/// Classifies the path of one file system object (no package member).
Classified ClassifyFile(std::string path)
{
    Classified result;
    if (std::any_of(path.begin(), path.end(), [](unsigned char c) { return c < 0x20 && c != '\t' && c != '\r' && c != '\n'; }))
    {
        result.kind = PathKind::Device; // control characters (an embedded NUL would hide the rest of the path)
        return result;
    }
    // Trim surrounding whitespace.
    const size_t first = path.find_first_not_of(" \t\r\n");
    if (first == std::string::npos)
    {
        return result;
    }
    path = path.substr(first, path.find_last_not_of(" \t\r\n") - first + 1);
    std::string lower = Lower(path);

    // URLs: "<scheme>:" with a scheme of two or more letters (one letter is a drive).
    const size_t colon = lower.find(':');
    if (colon != std::string::npos && colon >= 2)
    {
        const std::string scheme = lower.substr(0, colon);
        const bool schemeChars = std::all_of(scheme.begin(), scheme.end(), [](char c) { return std::isalnum(static_cast<unsigned char>(c)) || c == '+' || c == '-' || c == '.'; });
        if (schemeChars)
        {
            if (scheme == "anon")
            {
                result.kind = PathKind::Local; // anonymous layer identifiers never touch the file system
                result.normalized = lower;
                return result;
            }
            if (scheme == "file")
            {
                std::string rest = path.substr(colon + 1);
                if (rest.rfind("//", 0) != 0)
                {
                    result.kind = PathKind::Url;
                    return result;
                }
                rest = rest.substr(2);
                const size_t slash = rest.find('/');
                const std::string host = Lower(slash == std::string::npos ? rest : rest.substr(0, slash));
                if (!host.empty() && host != "localhost")
                {
                    // file://server/share/... is an SMB path.
                    std::string unc = "\\\\" + rest;
                    std::replace(unc.begin(), unc.end(), '/', '\\');
                    return ClassifyFile(unc);
                }
                std::string local = slash == std::string::npos ? std::string() : rest.substr(slash + 1);
                return ClassifyFile(local);
            }
            result.kind = PathKind::Url;
            return result;
        }
    }

    std::replace(lower.begin(), lower.end(), '/', '\\');
    if (StartsWith(lower, "\\\\?\\") || StartsWith(lower, "\\??\\") || StartsWith(lower, "\\\\.\\"))
    {
        // Win32 removes ".." segments of "//?/C:/../UNC/server/..." including the drive itself, so a prefixed path with a
        // parent segment never counts as a local drive path.
        const std::string rest = lower.substr(4);
        if (StartsWith(lower, "\\\\.\\") || HasParentSegment(rest))
        {
            result.kind = PathKind::Device;
            return result;
        }
        if (StartsWith(rest, "unc\\"))
        {
            lower = "\\\\" + rest.substr(4);
        }
        else if (HasDrive(rest) && rest.size() >= 3 && rest[2] == '\\')
        {
            lower = rest; // \\?\C:\... is a local drive path
        }
        else
        {
            result.kind = PathKind::Device;
            return result;
        }
    }
    if (IsDosDeviceName(lower))
    {
        result.kind = PathKind::Device;
        return result;
    }
    if (StartsWith(lower, "\\\\"))
    {
        // \\server\share\rest
        const std::string body = lower.substr(2);
        const size_t serverEnd = body.find('\\');
        if (serverEnd == std::string::npos || serverEnd == 0)
        {
            result.kind = PathKind::Unc;
            result.normalized = "\\\\" + body + "\\";
            return result;
        }
        const size_t shareEnd = body.find('\\', serverEnd + 1);
        const std::string server = body.substr(0, serverEnd);
        const std::string share = body.substr(serverEnd + 1, shareEnd == std::string::npos ? std::string::npos : shareEnd - serverEnd - 1);
        if (server == "." || server == ".." || server == "?" || share.empty() || share == "." || share == "..")
        {
            result.kind = PathKind::Device; // OpenUSD's path normalization would turn it into another server or device
            return result;
        }
        const std::string root = "\\\\" + server + "\\" + share + "\\";
        const std::string rest = shareEnd == std::string::npos ? std::string() : body.substr(shareEnd + 1);
        result.kind = PathKind::Unc;
        if (!NormalizeRooted(root, rest, result.normalized))
        {
            result.kind = PathKind::Device; // escapes the share: never allowed
        }
        return result;
    }
    if (HasDrive(lower) || StartsWith(lower, "\\"))
    {
        // Classify what Windows will really open. A drive-relative or rooted path takes the current folder into account,
        // which may itself be on a share.
        const std::string full = Win32FullPath(lower);
        if (HasDrive(full) && full.size() >= 3 && full[2] == '\\')
        {
            result.kind = PathKind::Local;
            result.normalized = full;
            return result;
        }
        if (StartsWith(full, "\\\\") && !StartsWith(full, "\\\\?\\") && !StartsWith(full, "\\\\.\\"))
        {
            return ClassifyFile(full);
        }
        result.kind = PathKind::Device;
        return result;
    }
    result.kind = PathKind::Local; // relative: every anchored candidate is classified again before it is probed
    result.normalized = lower;
    return result;
}

Classified Classify(const std::string& rawPath)
{
    return ClassifyFile(OuterPackagePath(rawPath));
}

std::string RootOf(const Classified& classified)
{
    if (classified.kind == PathKind::Unc)
    {
        // "\\server\share\..." -> "\\server\share\"
        const size_t serverEnd = classified.normalized.find('\\', 2);
        const size_t shareEnd = serverEnd == std::string::npos ? std::string::npos : classified.normalized.find('\\', serverEnd + 1);
        return shareEnd == std::string::npos ? classified.normalized : classified.normalized.substr(0, shareEnd + 1);
    }
    if (classified.kind == PathKind::Local && classified.normalized.size() >= 3 && classified.normalized[1] == ':')
    {
        return classified.normalized.substr(0, 3);
    }
    return std::string();
}

bool UnderAnyRoot(const std::string& normalized, const PolicyState& state)
{
    const auto under = [&](const std::string& root) {
        return normalized.size() + 1 >= root.size() && (normalized.rfind(root, 0) == 0 || normalized + "\\" == root);
    };
    for (const std::string& root : state.explicitRoots)
    {
        if (under(root))
        {
            return true;
        }
    }
    // Only the share of the document being worked on counts. The calling thread knows its document while an entry point
    // or the Storm thread runs; OpenUSD's worker threads carry the stage's resolver context instead.
    if (tlsHasDocument)
    {
        return !tlsDocumentRoot.empty() && under(tlsDocumentRoot);
    }
    if (guardActive.load())
    {
        const ArResolverContext context = ArGetResolver().GetCurrentContext();
        if (const ArDefaultResolverContext* folders = context.Get<ArDefaultResolverContext>(); folders != nullptr && !folders->GetSearchPath().empty())
        {
            return std::any_of(folders->GetSearchPath().begin(), folders->GetSearchPath().end(), [&](const std::string& folder) {
                const std::string root = RootOf(Classify(folder));
                return !root.empty() && state.automaticRoots.count(root) != 0 && under(root);
            });
        }
    }
    // A thread without any document information (e.g. a texture loader task): any open document's share.
    return std::any_of(state.automaticRoots.begin(), state.automaticRoots.end(), [&](const auto& entry) { return entry.second > 0 && under(entry.first); });
}

bool IsRemoteDrive(const std::string& normalized)
{
    if (normalized.size() < 3 || normalized[1] != ':')
    {
        return false;
    }
    const wchar_t root[4] = {static_cast<wchar_t>(std::toupper(static_cast<unsigned char>(normalized[0]))), L':', L'\\', 0};
    return GetDriveTypeW(root) == DRIVE_REMOTE;
}

std::string NormalizeRootArgument(const std::string& folder)
{
    Classified classified = Classify(folder);
    Require(classified.kind == PathKind::Unc || (classified.kind == PathKind::Local && classified.normalized.size() >= 3 && classified.normalized[1] == ':'),
            PV3D_E_INVALID_ARGUMENT, "The policy root must be an absolute drive or UNC folder.");
    std::string root = classified.normalized;
    if (root.empty() || root.back() != '\\')
    {
        root.push_back('\\');
    }
    return root;
}
} // namespace

CurrentDocumentScope::CurrentDocumentScope(const std::string& shareRoot) : hadDocument_(tlsHasDocument), previous_(tlsDocumentRoot)
{
    SetCurrentDocument(shareRoot);
}

CurrentDocumentScope::~CurrentDocumentScope()
{
    tlsHasDocument = hadDocument_;
    tlsDocumentRoot.swap(previous_);
}

void SetCurrentDocument(const std::string& shareRoot)
{
    tlsDocumentRoot = shareRoot;
    tlsHasDocument = true;
}

void ClearCurrentDocument() noexcept
{
    tlsHasDocument = false;
    tlsDocumentRoot.clear();
}

bool IsAssetPathAllowed(const std::string& assetPath)
{
    PolicyState& state = Policy();
    std::lock_guard lock(state.mutex);
    if ((state.flags & PV3D_POLICY_DISABLE_GUARD) != 0)
    {
        return true;
    }
    const Classified classified = Classify(assetPath);
    switch (classified.kind)
    {
    case PathKind::Empty:
        return true;
    case PathKind::Url:
    case PathKind::Device:
        return false;
    case PathKind::Unc:
        return UnderAnyRoot(classified.normalized, state);
    case PathKind::Local:
        if ((state.flags & PV3D_POLICY_REFUSE_REMOTE_DRIVES) != 0 && IsRemoteDrive(classified.normalized))
        {
            return UnderAnyRoot(classified.normalized, state);
        }
        return true;
    }
    return false;
}

std::string AcquireShareRootFor(const std::string& rootLayerPath)
{
    const Classified classified = Classify(rootLayerPath);
    std::string root;
    if (classified.kind == PathKind::Unc)
    {
        root = RootOf(classified);
    }
    else if (classified.kind == PathKind::Local && IsRemoteDrive(classified.normalized))
    {
        root = RootOf(classified);
    }
    if (root.empty())
    {
        return root;
    }
    PolicyState& state = Policy();
    std::lock_guard lock(state.mutex);
    ++state.automaticRoots[root];
    return root;
}

void ReleaseShareRoot(const std::string& root)
{
    if (root.empty())
    {
        return;
    }
    PolicyState& state = Policy();
    std::lock_guard lock(state.mutex);
    const auto found = state.automaticRoots.find(root);
    if (found != state.automaticRoots.end() && --found->second <= 0)
    {
        state.automaticRoots.erase(found);
    }
}

void SetPolicy(const char* documentRoot, uint32_t flags)
{
    Require((flags & ~(PV3D_POLICY_DISABLE_GUARD | PV3D_POLICY_REFUSE_REMOTE_DRIVES)) == 0, PV3D_E_INVALID_ARGUMENT, "Unknown policy flags.");
    std::string root;
    if (documentRoot != nullptr)
    {
        root = NormalizeRootArgument(documentRoot);
    }
    PolicyState& state = Policy();
    std::lock_guard lock(state.mutex);
    state.flags = flags;
    if (documentRoot == nullptr)
    {
        state.explicitRoots.clear();
    }
    else if (std::find(state.explicitRoots.begin(), state.explicitRoots.end(), root) == state.explicitRoots.end())
    {
        state.explicitRoots.push_back(root);
    }
}

uint32_t PolicyFlags() noexcept
{
    PolicyState& state = Policy();
    std::lock_guard lock(state.mutex);
    return state.flags;
}

void RecordRefusedAsset(const std::string& assetPath, const std::string& anchor)
{
    PolicyState& state = Policy();
    std::lock_guard lock(state.mutex);
    if (state.refused.size() >= 1000 || !state.refusedSeen.insert(assetPath).second)
    {
        return;
    }
    std::string message = "Skipped external asset '" + assetPath + "'";
    if (!anchor.empty())
    {
        message += " (referenced from '" + anchor + "')";
    }
    message += ": network, device and URL asset paths are not allowed.";
    state.refused.push_back(std::move(message));
}

static std::vector<std::string> DrainRefusedAssets()
{
    PolicyState& state = Policy();
    std::lock_guard lock(state.mutex);
    std::vector<std::string> drained;
    drained.swap(state.refused);
    state.refusedSeen.clear();
    return drained;
}

static std::recursive_mutex refusedAssetScopeMutex;

RefusedAssetScope::RefusedAssetScope() : lock_(refusedAssetScopeMutex)
{
    DrainRefusedAssets(); // what other operations (a Storm frame) left behind
}

std::vector<std::string> RefusedAssetScope::Take() const
{
    return DrainRefusedAssets();
}

namespace
{
/// The target of a symbolic link or junction ("" when `path` is not one, or when it cannot be read). Opening with
/// FILE_FLAG_OPEN_REPARSE_POINT reads the link itself and never touches its target.
std::wstring LinkTarget(const std::wstring& path)
{
    const DWORD attributes = GetFileAttributesW(path.c_str());
    if (attributes == INVALID_FILE_ATTRIBUTES || (attributes & FILE_ATTRIBUTE_REPARSE_POINT) == 0)
    {
        return {};
    }
    const HANDLE file = CreateFileW(path.c_str(), 0, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
                                    FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS, nullptr);
    if (file == INVALID_HANDLE_VALUE)
    {
        return {};
    }
    // REPARSE_DATA_BUFFER (ntifs.h): tag, data length, reserved, then the substitute name offset/length in bytes.
    alignas(8) uint8_t buffer[MAXIMUM_REPARSE_DATA_BUFFER_SIZE] = {};
    DWORD bytes = 0;
    const BOOL ok = DeviceIoControl(file, FSCTL_GET_REPARSE_POINT, nullptr, 0, buffer, sizeof(buffer), &bytes, nullptr);
    CloseHandle(file);
    if (!ok || bytes < 16)
    {
        return {};
    }
    uint32_t tag = 0;
    uint16_t offset = 0;
    uint16_t length = 0;
    std::memcpy(&tag, buffer, sizeof(tag));
    std::memcpy(&offset, buffer + 8, sizeof(offset));
    std::memcpy(&length, buffer + 10, sizeof(length));
    if (tag != IO_REPARSE_TAG_SYMLINK && tag != IO_REPARSE_TAG_MOUNT_POINT)
    {
        return {}; // cloud files, app execution aliases, ...: not a redirection to another path
    }
    const size_t names = tag == IO_REPARSE_TAG_SYMLINK ? 20 : 16;
    if (names + offset + length > bytes)
    {
        return {};
    }
    std::wstring target(length / sizeof(wchar_t), L'\0');
    std::memcpy(target.data(), buffer + names + offset, target.size() * sizeof(wchar_t));
    return target;
}
} // namespace

bool CrossesRemoteLink(const std::string& absolutePath)
{
    if ((PolicyFlags() & PV3D_POLICY_DISABLE_GUARD) != 0)
    {
        return false;
    }
    std::filesystem::path pending = PathFromUtf8(absolutePath).lexically_normal();
    for (int links = 0; links < 32; ++links)
    {
        if (!HasDrive(PathToUtf8(pending)))
        {
            return false; // a share path that IsAssetPathAllowed accepted
        }
        std::filesystem::path walked = pending.root_path();
        std::filesystem::path next;
        const std::filesystem::path relative = pending.relative_path();
        for (auto part = relative.begin(); part != relative.end(); ++part)
        {
            const std::filesystem::path parent = walked;
            walked /= *part;
            const std::wstring target = LinkTarget(walked.native());
            if (target.empty())
            {
                continue;
            }
            if (target.rfind(L"\\??\\Volume{", 0) == 0)
            {
                continue; // a volume mounted in a folder: local storage
            }
            const std::filesystem::path redirected =
                std::filesystem::path(target.rfind(L"\\??\\", 0) == 0 && target.size() > 5 && target[5] == L':' ? target.substr(4) : target);
            const bool relativeLink = redirected.root_path().empty();
            if (!relativeLink && !IsAssetPathAllowed(PathToUtf8(redirected)))
            {
                return true;
            }
            next = (relativeLink ? parent / redirected : redirected).lexically_normal();
            for (++part; part != relative.end(); ++part)
            {
                next /= *part;
            }
            break;
        }
        if (next.empty())
        {
            return false;
        }
        pending = next.lexically_normal();
    }
    return true; // a link cycle
}

namespace
{
struct LayerCounter
{
    std::mutex mutex;
    bool active = false;
    bool exceeded = false;
    std::set<std::string> opened;
};

LayerCounter& Layers()
{
    static LayerCounter* counter = new LayerCounter();
    return *counter;
}
} // namespace

LayerBudgetScope::LayerBudgetScope()
{
    LayerCounter& counter = Layers();
    std::lock_guard lock(counter.mutex);
    counter.active = true;
    counter.exceeded = false;
    counter.opened.clear();
}

LayerBudgetScope::~LayerBudgetScope()
{
    LayerCounter& counter = Layers();
    std::lock_guard lock(counter.mutex);
    counter.active = false;
    counter.opened.clear();
}

bool LayerBudgetScope::Exceeded() const
{
    LayerCounter& counter = Layers();
    std::lock_guard lock(counter.mutex);
    return counter.exceeded;
}

bool CountOpenedLayer(const std::string& path)
{
    const std::string extension = ExtensionOf(path);
    if (extension != "usd" && extension != "usda" && extension != "usdc" && extension != "usdz")
    {
        return true;
    }
    LayerCounter& counter = Layers();
    std::lock_guard lock(counter.mutex);
    if (!counter.active || counter.opened.count(path) != 0)
    {
        return true;
    }
    if (counter.opened.size() >= PV3D_MAX_LAYERS)
    {
        counter.exceeded = true;
        return false;
    }
    counter.opened.insert(path);
    return true;
}

bool GuardResolverActive() noexcept
{
    return guardActive.load();
}

} // namespace pv3d

PXR_NAMESPACE_USING_DIRECTIVE

/// The guard resolver (global namespace so its TfType name is exactly "Pv3dGuardResolver", as declared in
/// pv3d/plugInfo.json). Selected with ArSetPreferredResolver in pv3d_init.
class Pv3dGuardResolver : public ArDefaultResolver
{
public:
    Pv3dGuardResolver() = default;

protected:
    std::string _CreateIdentifier(const std::string& assetPath, const ArResolvedPath& anchorAssetPath) const override
    {
        // Refused paths are returned unanchored so _Resolve sees (and records) the original text.
        if (!pv3d::IsAssetPathAllowed(assetPath))
        {
            return assetPath;
        }
        return ArDefaultResolver::_CreateIdentifier(assetPath, anchorAssetPath);
    }

    std::string _CreateIdentifierForNewAsset(const std::string& assetPath, const ArResolvedPath& anchorAssetPath) const override
    {
        if (!pv3d::IsAssetPathAllowed(assetPath))
        {
            return assetPath;
        }
        return ArDefaultResolver::_CreateIdentifierForNewAsset(assetPath, anchorAssetPath);
    }

    /// The default resolver's search order (current folder, then the document folder of the bound context), but every
    /// anchored candidate is normalized and checked *before* the file system sees it.
    ArResolvedPath _Resolve(const std::string& assetPath) const override
    {
        if (assetPath.empty())
        {
            return ArResolvedPath();
        }
        if (!pv3d::IsAssetPathAllowed(assetPath))
        {
            pv3d::RecordRefusedAsset(assetPath, std::string());
            return ArResolvedPath();
        }
        if (!TfIsRelativePath(assetPath))
        {
            return Probe(assetPath, assetPath);
        }
        if (ArResolvedPath resolved = Probe(TfStringCatPaths(ArchGetCwd(), assetPath), assetPath))
        {
            return resolved;
        }
        const bool fileRelative = TfStringStartsWith(assetPath, "./") || TfStringStartsWith(assetPath, "../") || TfStringStartsWith(assetPath, ".\\") ||
                                  TfStringStartsWith(assetPath, "..\\");
        const ArDefaultResolverContext* context = fileRelative ? nullptr : _GetCurrentContextObject<ArDefaultResolverContext>();
        if (context != nullptr)
        {
            for (const std::string& folder : context->GetSearchPath())
            {
                if (ArResolvedPath resolved = Probe(TfStringCatPaths(folder, assetPath), assetPath))
                {
                    return resolved;
                }
            }
        }
        return ArResolvedPath();
    }

    ArResolvedPath _ResolveForNewAsset(const std::string& assetPath) const override
    {
        if (!pv3d::IsAssetPathAllowed(assetPath))
        {
            pv3d::RecordRefusedAsset(assetPath, std::string());
            return ArResolvedPath();
        }
        ArResolvedPath resolved = ArDefaultResolver::_ResolveForNewAsset(assetPath);
        if (!pv3d::IsAssetPathAllowed(resolved.GetPathString()))
        {
            pv3d::RecordRefusedAsset(assetPath, std::string());
            return ArResolvedPath();
        }
        return resolved;
    }

    ArTimestamp _GetModificationTimestamp(const std::string& path, const ArResolvedPath& resolvedPath) const override
    {
        if (!pv3d::IsAssetPathAllowed(resolvedPath.GetPathString()))
        {
            return ArTimestamp();
        }
        return ArDefaultResolver::_GetModificationTimestamp(path, resolvedPath);
    }

    std::shared_ptr<ArAsset> _OpenAsset(const ArResolvedPath& resolvedPath) const override
    {
        if (!pv3d::IsAssetPathAllowed(resolvedPath.GetPathString()))
        {
            pv3d::RecordRefusedAsset(resolvedPath.GetPathString(), std::string());
            return nullptr;
        }
        if (!pv3d::CountOpenedLayer(resolvedPath.GetPathString()))
        {
            return nullptr;
        }
        return ArDefaultResolver::_OpenAsset(resolvedPath);
    }

    std::shared_ptr<ArWritableAsset> _OpenAssetForWrite(const ArResolvedPath& resolvedPath, WriteMode writeMode) const override
    {
        if (!pv3d::IsAssetPathAllowed(resolvedPath.GetPathString()))
        {
            pv3d::RecordRefusedAsset(resolvedPath.GetPathString(), std::string());
            return nullptr;
        }
        return ArDefaultResolver::_OpenAssetForWrite(resolvedPath, writeMode);
    }

private:
    static ArResolvedPath Probe(const std::string& candidate, const std::string& authored)
    {
        const std::string absolute = pv3d::IsAssetPathAllowed(candidate) ? TfAbsPath(candidate) : std::string();
        if (absolute.empty() || !pv3d::IsAssetPathAllowed(absolute) || pv3d::CrossesRemoteLink(absolute))
        {
            pv3d::RecordRefusedAsset(authored, std::string());
            return ArResolvedPath();
        }
        return TfPathExists(absolute) ? ArResolvedPath(absolute) : ArResolvedPath();
    }
};

namespace pv3d
{

bool InstallGuardResolver(std::string& reason)
{
    const TfType type = PlugRegistry::FindTypeByName("Pv3dGuardResolver");
    if (type.IsUnknown() || !type.IsA<ArResolver>())
    {
        reason = "the Pv3dGuardResolver type is not registered (pv3d/plugInfo.json missing next to the DLL?)";
        return false;
    }
    ArSetPreferredResolver("Pv3dGuardResolver");
    // Probe: a URL must be refused (and recorded) by the active resolver. The default resolver would treat it as a
    // relative local path, so the probe never touches the network.
    const RefusedAssetScope refusals;
    const ArResolvedPath probe = ArGetResolver().Resolve("http://pv3d-guard.invalid/probe.usda");
    const std::vector<std::string> refused = refusals.Take();
    if (!probe.empty() || refused.empty())
    {
        reason = "the active primary resolver is '" + ArchGetDemangled(typeid(ArGetUnderlyingResolver())) + "', not Pv3dGuardResolver";
        return false;
    }
    guardActive.store(true);
    return true;
}

} // namespace pv3d

PXR_NAMESPACE_OPEN_SCOPE
AR_DEFINE_RESOLVER(Pv3dGuardResolver, ArDefaultResolver);
PXR_NAMESPACE_CLOSE_SCOPE
