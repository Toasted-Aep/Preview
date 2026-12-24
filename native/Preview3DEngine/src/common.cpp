// Error handling, the two-call buffer protocol, argument parsing and diagnostics capture.
#include "internal.h"

#include <pxr/base/gf/half.h>
#include <pxr/base/gf/quatd.h>
#include <pxr/base/gf/quatf.h>
#include <pxr/base/gf/quath.h>
#include <pxr/base/tf/diagnosticMgr.h>
#include <pxr/base/tf/errorMark.h>
#include <pxr/base/tf/stringUtils.h>
#include <pxr/base/vt/array.h>
#include <pxr/base/vt/value.h>
#include <pxr/usd/sdf/assetPath.h>

#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cstdio>
#include <malloc.h>
#include <new>
#include <sstream>

namespace pv3d
{
namespace
{
thread_local std::string tlsLastError;
thread_local DiagnosticCapture* tlsCapture = nullptr;

class CaptureDelegate final : public TfDiagnosticMgr::Delegate
{
public:
    void IssueError(TfError const& err) override { Forward(err.GetCommentary()); }
    void IssueFatalError(TfCallContext const&, std::string const& msg) override { Forward(msg); }
    void IssueStatus(TfStatus const&) override {}
    void IssueWarning(TfWarning const& warning) override { Forward(warning.GetCommentary()); }

private:
    static void Forward(const std::string& message)
    {
        // PV3D_DIAGNOSTICS_TO_STDERR=1 echoes every OpenUSD diagnostic (troubleshooting renderer/driver problems).
        static const bool echo = [] {
            char value[8] = {};
            return GetEnvironmentVariableA("PV3D_DIAGNOSTICS_TO_STDERR", value, sizeof(value)) > 0 && value[0] == '1';
        }();
        if (echo)
        {
            std::fprintf(stderr, "[pv3d diagnostic] %s\n", message.c_str());
        }
        if (tlsCapture != nullptr)
        {
            tlsCapture->Add(message);
        }
    }
};
} // namespace

void Fail(pv3d_status status, const std::string& message)
{
    throw Error(status, message);
}

void Require(bool condition, pv3d_status status, const std::string& message)
{
    if (!condition)
    {
        Fail(status, message);
    }
}

void RequireArg(const void* pointer, const char* name)
{
    if (pointer == nullptr)
    {
        Fail(PV3D_E_INVALID_ARGUMENT, std::string("The argument '") + name + "' must not be NULL.");
    }
}

void SetLastError(const std::string& message) noexcept
{
    try
    {
        tlsLastError = message;
    }
    catch (...)
    {
        tlsLastError.clear();
    }
}

const char* LastErrorPointer() noexcept
{
    return tlsLastError.c_str();
}

namespace
{
std::atomic<bool> engineFaulted{false};

int FaultFilter(DWORD code) noexcept
{
    switch (code)
    {
    case EXCEPTION_ACCESS_VIOLATION:
    case EXCEPTION_IN_PAGE_ERROR:
    case EXCEPTION_STACK_OVERFLOW:
    case EXCEPTION_ILLEGAL_INSTRUCTION:
    case EXCEPTION_PRIV_INSTRUCTION:
    case EXCEPTION_INT_DIVIDE_BY_ZERO:
    case EXCEPTION_ARRAY_BOUNDS_EXCEEDED:
    case EXCEPTION_DATATYPE_MISALIGNMENT:
        return EXCEPTION_EXECUTE_HANDLER;
    default:
        return EXCEPTION_CONTINUE_SEARCH; // C++ exceptions, breakpoints and fail-fast exceptions pass through
    }
}

/// Runs body and returns the code of a contained hardware fault (0 = none). No C++ object may live in this frame.
DWORD InvokeContained(const std::function<void()>& body)
{
    __try
    {
        body();
        return 0;
    }
    __except (FaultFilter(GetExceptionCode()))
    {
        return GetExceptionCode();
    }
}

struct DocumentReset
{
    ~DocumentReset() { ClearCurrentDocument(); }
};
} // namespace

bool EngineFaulted() noexcept
{
    return engineFaulted.load();
}

void RunContained(const std::function<void()>& body)
{
    const DWORD code = InvokeContained(body);
    if (code == 0)
    {
        return;
    }
    if (code == EXCEPTION_STACK_OVERFLOW)
    {
        _resetstkoflw();
    }
    // The faulting frames were not unwound: locks may be held and library state may be inconsistent.
    engineFaulted.store(true);
    char text[16];
    std::snprintf(text, sizeof(text), "0x%08lX", static_cast<unsigned long>(code));
    Fail(PV3D_E_FAULTED, std::string("the document made the 3D engine fail (native fault ") + text +
                             "). The file is probably damaged. Restart the application to use 3D documents again.");
}

pv3d_status Guarded(const char* function, const std::function<void()>& body) noexcept
{
    try
    {
        tlsLastError.clear();
        if (engineFaulted.load())
        {
            Fail(PV3D_E_FAULTED, "the 3D engine stopped after a damaged document. Restart the application to use 3D documents again.");
        }
        const DocumentReset reset;
        RunContained(body);
        return PV3D_OK;
    }
    catch (const Error& error)
    {
        SetLastError(std::string(function) + ": " + error.what());
        return error.Status();
    }
    catch (const std::bad_alloc&)
    {
        SetLastError(std::string(function) + ": out of memory.");
        return PV3D_E_BUDGET;
    }
    catch (const std::exception& ex)
    {
        SetLastError(std::string(function) + ": " + ex.what());
        return PV3D_E_INTERNAL;
    }
    catch (...)
    {
        SetLastError(std::string(function) + ": unknown native exception.");
        return PV3D_E_INTERNAL;
    }
}

void RequireInitialized()
{
    Require(IsInitialized(), PV3D_E_NOT_INITIALIZED, "pv3d_init has not been called successfully.");
}

void PackedStrings::Add(std::string_view value)
{
    // Embedded NULs would break the list; they cannot occur in USD names, paths or values we format.
    const size_t cut = value.find('\0');
    bytes_.append(value.substr(0, cut));
    bytes_.push_back('\0');
    ++count_;
}

namespace
{
void WriteBytes(const char* data, size_t size, char* buffer, uint32_t capacity, uint32_t* required)
{
    Require(size <= 0xFFFFFFFFull, PV3D_E_BUDGET, "The output is larger than 4 GB.");
    if (required != nullptr)
    {
        *required = static_cast<uint32_t>(size);
    }
    if (buffer == nullptr)
    {
        return;
    }
    if (capacity < size)
    {
        Fail(PV3D_E_BUFFER_TOO_SMALL, "The buffer is too small (" + std::to_string(capacity) + " < " + std::to_string(size) + " bytes).");
    }
    if (size > 0)
    {
        std::memcpy(buffer, data, size);
    }
}
} // namespace

void WriteText(const std::string& text, char* buffer, uint32_t capacity, uint32_t* required)
{
    const size_t cut = text.find('\0');
    const std::string_view view = std::string_view(text).substr(0, cut);
    std::string withTerminator(view);
    withTerminator.push_back('\0');
    WriteBytes(withTerminator.data(), withTerminator.size(), buffer, capacity, required);
}

void WritePacked(const PackedStrings& list, char* buffer, uint32_t capacity, uint32_t* required, uint32_t* count)
{
    if (count != nullptr)
    {
        *count = list.Count();
    }
    WriteBytes(list.Bytes().data(), list.Bytes().size(), buffer, capacity, required);
}

std::vector<std::string> ParsePacked(const char* data, uint32_t bytes, uint32_t count)
{
    std::vector<std::string> result;
    if (count == 0)
    {
        return result;
    }
    RequireArg(data, "packed list");
    result.reserve(count);
    uint32_t offset = 0;
    for (uint32_t i = 0; i < count; ++i)
    {
        const void* end = offset < bytes ? std::memchr(data + offset, '\0', bytes - offset) : nullptr;
        Require(end != nullptr, PV3D_E_INVALID_ARGUMENT, "The packed string list is shorter than its count.");
        const uint32_t length = static_cast<uint32_t>(static_cast<const char*>(end) - (data + offset));
        result.emplace_back(data + offset, length);
        offset += length + 1;
    }
    return result;
}

std::string ArgString(const char* text, const char* name, bool allowEmpty)
{
    RequireArg(text, name);
    std::string value(text);
    Require(allowEmpty || !value.empty(), PV3D_E_INVALID_ARGUMENT, std::string("The argument '") + name + "' must not be empty.");
    return value;
}

SdfPath ParsePrimPath(const char* text, bool allowRoot)
{
    const std::string value = ArgString(text, "primPath");
    Require(SdfPath::IsValidPathString(value), PV3D_E_INVALID_ARGUMENT, "Invalid prim path '" + value + "'.");
    const SdfPath path(value);
    if (allowRoot && path == SdfPath::AbsoluteRootPath())
    {
        return path;
    }
    Require(path.IsAbsolutePath() && path.IsPrimPath(), PV3D_E_INVALID_ARGUMENT, "'" + value + "' is not an absolute prim path.");
    return path;
}

UsdTimeCode ToTimeCode(double timeCode) noexcept
{
    return std::isnan(timeCode) ? UsdTimeCode::Default() : UsdTimeCode(timeCode);
}

void StoreMatrix(const GfMatrix4d& matrix, float* out16) noexcept
{
    const double* data = matrix.GetArray();
    for (int i = 0; i < 16; ++i)
    {
        out16[i] = static_cast<float>(data[i]);
    }
}

GfMatrix4d LoadMatrix(const float* in16) noexcept
{
    GfMatrix4d matrix;
    double* data = matrix.GetArray();
    for (int i = 0; i < 16; ++i)
    {
        data[i] = in16[i];
    }
    return matrix;
}

GfMatrix4d LoadMatrix(const double* in16) noexcept
{
    GfMatrix4d matrix;
    std::memcpy(matrix.GetArray(), in16, sizeof(double) * 16);
    return matrix;
}

DiagnosticCapture::DiagnosticCapture() : previous_(tlsCapture)
{
    tlsCapture = this;
}

DiagnosticCapture::~DiagnosticCapture()
{
    if (previous_ != nullptr)
    {
        for (const std::string& message : messages_)
        {
            previous_->Add(message);
        }
    }
    tlsCapture = previous_;
}

void DiagnosticCapture::Add(const std::string& message)
{
    if (message.empty() || messages_.size() >= 200)
    {
        return;
    }
    if (std::find(messages_.begin(), messages_.end(), message) == messages_.end())
    {
        messages_.push_back(message);
    }
}

void InstallDiagnosticDelegate()
{
    static CaptureDelegate* instance = [] {
        auto* created = new CaptureDelegate();
        TfDiagnosticMgr::GetInstance().AddDelegate(created);
        return created;
    }();
    (void)instance;
}

namespace
{
template <typename T>
void AppendScalar(std::ostringstream& out, const T& value)
{
    if constexpr (std::is_same_v<T, std::string> || std::is_same_v<T, TfToken>)
    {
        out << '"' << value << '"';
    }
    else if constexpr (std::is_same_v<T, SdfAssetPath>)
    {
        out << '@' << value.GetAssetPath() << '@';
    }
    else if constexpr (std::is_same_v<T, bool>)
    {
        out << (value ? "true" : "false");
    }
    else if constexpr (std::is_same_v<T, unsigned char>)
    {
        out << static_cast<int>(value);
    }
    else
    {
        out << value;
    }
}

template <typename T>
bool TryFormatArray(const VtValue& value, size_t maxElements, bool* truncated, std::ostringstream& out)
{
    if (!value.IsHolding<VtArray<T>>())
    {
        return false;
    }
    const VtArray<T>& array = value.UncheckedGet<VtArray<T>>();
    out << '[';
    const size_t shown = std::min(array.size(), maxElements);
    for (size_t i = 0; i < shown; ++i)
    {
        if (i > 0)
        {
            out << ", ";
        }
        AppendScalar(out, array[i]);
    }
    if (array.size() > shown)
    {
        out << ", ... (" << array.size() << " items)";
        if (truncated != nullptr)
        {
            *truncated = true;
        }
    }
    out << ']';
    return true;
}

template <typename... Ts>
bool FormatAnyArray(const VtValue& value, size_t maxElements, bool* truncated, std::ostringstream& out)
{
    return (TryFormatArray<Ts>(value, maxElements, truncated, out) || ...);
}
} // namespace

std::string FormatValue(const VtValue& value, size_t maxElements, bool* truncated)
{
    if (value.IsEmpty())
    {
        return std::string();
    }
    std::ostringstream out;
    if (value.IsArrayValued())
    {
        if (FormatAnyArray<float, double, int, unsigned int, int64_t, uint64_t, bool, unsigned char, GfHalf, GfVec2f, GfVec3f,
                           GfVec4f, GfVec2d, GfVec3d, GfVec4d, GfVec2i, GfVec3i, GfVec4i, GfVec2h, GfVec3h, GfVec4h, GfQuatf, GfQuath,
                           GfQuatd, GfMatrix4d, GfMatrix3d, GfMatrix2d, TfToken, std::string, SdfAssetPath>(value, maxElements, truncated, out))
        {
            return out.str();
        }
        out << value.GetTypeName() << " [" << value.GetArraySize() << " items]";
        return out.str();
    }
    if (value.IsHolding<std::string>())
    {
        return value.UncheckedGet<std::string>();
    }
    if (value.IsHolding<TfToken>())
    {
        return value.UncheckedGet<TfToken>().GetString();
    }
    if (value.IsHolding<SdfAssetPath>())
    {
        return "@" + value.UncheckedGet<SdfAssetPath>().GetAssetPath() + "@";
    }
    if (value.IsHolding<bool>())
    {
        return value.UncheckedGet<bool>() ? "true" : "false";
    }
    std::string text = TfStringify(value);
    if (text.size() > 4096)
    {
        text.resize(4096);
        text += "...";
        if (truncated != nullptr)
        {
            *truncated = true;
        }
    }
    return text;
}

} // namespace pv3d
