// Preview3DEngineCheck.exe: opens and extracts one document in a process of its own before the application opens it.
//
// OpenUSD's crate reader can fault, loop forever or ask for absurd amounts of memory on damaged files, and a native fault
// cannot be contained reliably once it happens on one of the library's worker threads. The application runs this program
// first and opens the document itself only when the program ends with exit code 0. A document that is merely invalid also
// ends with 0: the application then reports the engine's own error message.
//
// Usage: Preview3DEngineCheck.exe <document> [<memory limit in MB> [<time limit in seconds>]]      (0 = no limit)
// The program enforces both limits itself, so it never outlives them even when the application ended meanwhile.
// Exit codes: 0 = safe to open, 2 = usage, 3 = the engine faulted, 4 = out of memory, 5 = time limit reached. Any other
// code comes from the system (for example a fail-fast after heap corruption) and also means "do not open".
#include "pv3d.h"

#include <windows.h>

#include <new.h>

#include <algorithm>
#include <cmath>
#include <cstdlib>
#include <cstring>
#include <cwchar>
#include <filesystem>
#include <limits>
#include <string>
#include <thread>
#include <vector>

namespace
{
constexpr int kExitSafe = 0;
constexpr int kExitUsage = 2;
constexpr int kExitFaulted = 3;
constexpr int kExitOutOfMemory = 4;
constexpr int kExitTimeLimit = 5;
/// Documents up to this size are also written back once, which reads every value of the root layer (as saving does).
constexpr uintmax_t kRewriteLimit = 64ull * 1024 * 1024;

LONG WINAPI OnUnhandled(EXCEPTION_POINTERS*)
{
    TerminateProcess(GetCurrentProcess(), kExitFaulted); // no error dialog, no crash report
    return EXCEPTION_EXECUTE_HANDLER;
}

/// Called by every module's operator new and malloc (they share one runtime). OpenUSD swallows bad_alloc while it unpacks
/// a crate and then reports an invalid file; the application must not retry such a file without a limit.
int OnOutOfMemory(size_t)
{
    TerminateProcess(GetCurrentProcess(), kExitOutOfMemory);
    return 0;
}

void ApplyLimits(unsigned long long memoryMegabytes, unsigned long seconds)
{
    _set_new_handler(OnOutOfMemory);
    _set_new_mode(1);
    if (memoryMegabytes > 0)
    {
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{};
        limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_PROCESS_MEMORY;
        limits.ProcessMemoryLimit = static_cast<SIZE_T>(memoryMegabytes) << 20;
        const HANDLE job = CreateJobObjectW(nullptr, nullptr); // lives until the process ends
        if (job != nullptr && SetInformationJobObject(job, JobObjectExtendedLimitInformation, &limits, sizeof(limits)))
        {
            AssignProcessToJobObject(job, GetCurrentProcess());
        }
    }
    if (seconds > 0)
    {
        std::thread([seconds] {
            Sleep(seconds * 1000);
            TerminateProcess(GetCurrentProcess(), kExitTimeLimit);
        }).detach();
    }
}

std::string Utf8(const std::wstring& text)
{
    const int length = WideCharToMultiByte(CP_UTF8, 0, text.c_str(), static_cast<int>(text.size()), nullptr, 0, nullptr, nullptr);
    std::string result(static_cast<size_t>(length), '\0');
    WideCharToMultiByte(CP_UTF8, 0, text.c_str(), static_cast<int>(text.size()), result.data(), length, nullptr, nullptr);
    return result;
}

/// Ends the process when the engine reported a contained fault or ran out of memory.
pv3d_status Checked(pv3d_status status)
{
    if (status == PV3D_E_FAULTED)
    {
        TerminateProcess(GetCurrentProcess(), kExitFaulted);
    }
    if (status == PV3D_E_BUDGET && std::strstr(pv3d_last_error_utf8(), "out of memory") != nullptr)
    {
        TerminateProcess(GetCurrentProcess(), kExitOutOfMemory);
    }
    return status;
}

void ReadProperties(pv3d_stage stage, const std::string& root)
{
    std::vector<std::string> pending = {root};
    for (size_t visited = 0; !pending.empty() && visited < 100000; ++visited)
    {
        const std::string path = std::move(pending.back());
        pending.pop_back();
        pv3d_prim_info info{};
        uint32_t required = 0;
        Checked(pv3d_prim_get_info(stage, path.c_str(), std::nan(""), &info, nullptr, 0, &required));
        uint32_t count = 0;
        Checked(pv3d_prim_properties(stage, path.c_str(), std::nan(""), nullptr, 0, &required, nullptr, 0, &count));
        if (Checked(pv3d_prim_children(stage, path.c_str(), nullptr, 0, &required, &count)) != PV3D_OK || count == 0)
        {
            continue;
        }
        std::vector<char> buffer(required);
        if (Checked(pv3d_prim_children(stage, path.c_str(), buffer.data(), required, &required, &count)) != PV3D_OK)
        {
            continue;
        }
        for (const char* child = buffer.data(); child < buffer.data() + buffer.size(); child += std::string(child).size() + 1)
        {
            pending.emplace_back(child);
        }
    }
}

void Extract(pv3d_stage stage, double time)
{
    pv3d_extraction extraction = PV3D_NULL_HANDLE;
    pv3d_extract_counts counts{};
    if (Checked(pv3d_extract_begin(stage, time, 1, 0, nullptr, 0, 0, &extraction, &counts)) != PV3D_OK)
    {
        return;
    }
    for (uint32_t i = 0; i < counts.volume_count; ++i)
    {
        pv3d_volume_info info{};
        uint32_t required = 0;
        Checked(pv3d_extract_volume_info(extraction, i, 32ull * 32 * 32, &info, nullptr, 0, &required));
    }
    Checked(pv3d_extract_end(extraction));
}

void Rewrite(pv3d_stage stage)
{
    wchar_t folder[MAX_PATH + 1] = {};
    wchar_t file[MAX_PATH + 1] = {};
    if (GetTempPathW(MAX_PATH + 1, folder) == 0 || GetTempFileNameW(folder, L"pv3", 0, file) == 0)
    {
        return;
    }
    const std::filesystem::path target = std::filesystem::path(file).replace_extension(L".usdc");
    Checked(pv3d_stage_export(stage, Utf8(target.native()).c_str(), PV3D_FORMAT_USDC, 0));
    std::error_code ignored;
    std::filesystem::remove(target, ignored);
    std::filesystem::remove(file, ignored);
}
} // namespace

int wmain(int argc, wchar_t** argv)
{
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX | SEM_NOOPENFILEERRORBOX);
    SetUnhandledExceptionFilter(OnUnhandled);
    if (argc < 2 || argc > 4)
    {
        return kExitUsage;
    }
    ApplyLimits(argc > 2 ? std::wcstoull(argv[2], nullptr, 10) : 0, argc > 3 ? std::wcstoul(argv[3], nullptr, 10) : 0);
    const std::filesystem::path path(argv[1]);
    pv3d_stage stage = PV3D_NULL_HANDLE;
    if (Checked(pv3d_init(nullptr)) == PV3D_OK && Checked(pv3d_stage_open(Utf8(path.native()).c_str(), PV3D_LOAD_ALL, &stage)) == PV3D_OK)
    {
        pv3d_stage_info info{};
        Checked(pv3d_stage_get_info(stage, &info));
        ReadProperties(stage, "/");
        Extract(stage, std::nan(""));
        if ((info.flags & PV3D_STAGE_HAS_ANIMATION) != 0 && std::isfinite(info.start_time_code) && std::isfinite(info.end_time_code))
        {
            for (const double t : {0.0, 0.5, 1.0})
            {
                Extract(stage, info.start_time_code + t * (info.end_time_code - info.start_time_code));
            }
        }
        std::error_code ec;
        const uintmax_t size = std::filesystem::file_size(path, ec);
        if (!ec && size <= kRewriteLimit && (info.flags & PV3D_STAGE_SYNTHETIC) == 0)
        {
            Rewrite(stage);
        }
        Checked(pv3d_stage_close(stage));
    }
    // Skip the libraries' process shutdown: the answer is known, and nothing here needs flushing.
    TerminateProcess(GetCurrentProcess(), kExitSafe);
    return kExitSafe;
}
