// A minimal test framework for the native engine tests (pv3d_tests): registration, checks, skips and a runner that
// executes one group per process (CTest runs every group as its own test; exit code 77 = skipped).
#pragma once

#include "pv3d.h"

#include <cmath>
#include <cstdio>
#include <exception>
#include <filesystem>
#include <string>
#include <vector>

namespace pv3dtest
{
struct TestCase
{
    const char* group;
    const char* name;
    void (*body)();
};

inline std::vector<TestCase>& Registry()
{
    static std::vector<TestCase> tests;
    return tests;
}

/// The per-group working folder (fresh for every run).
inline std::filesystem::path& WorkDir()
{
    static std::filesystem::path path;
    return path;
}

class Failure : public std::exception
{
public:
    Failure(const char* file, int line, std::string message) : message_(std::string(file) + "(" + std::to_string(line) + "): " + std::move(message)) {}
    const char* what() const noexcept override { return message_.c_str(); }

private:
    std::string message_;
};

class Skip : public std::exception
{
public:
    explicit Skip(std::string reason) : reason_(std::move(reason)) {}
    const char* what() const noexcept override { return reason_.c_str(); }

private:
    std::string reason_;
};

inline std::string StatusText(pv3d_status status)
{
    return std::to_string(status) + " (" + pv3d_last_error_utf8() + ")";
}
} // namespace pv3dtest

#define PV3D_TEST(group, name)                                                                                                 \
    static void pv3d_test_##group##_##name();                                                                                  \
    static const bool pv3d_registered_##group##_##name =                                                                       \
        (pv3dtest::Registry().push_back({#group, #name, &pv3d_test_##group##_##name}), true);                                  \
    static void pv3d_test_##group##_##name()

#define CHECK(condition)                                                                                                       \
    do                                                                                                                         \
    {                                                                                                                          \
        if (!(condition))                                                                                                      \
            throw pv3dtest::Failure(__FILE__, __LINE__, "CHECK(" #condition ") failed");                                       \
    } while (0)

#define CHECK_MSG(condition, message)                                                                                          \
    do                                                                                                                         \
    {                                                                                                                          \
        if (!(condition))                                                                                                      \
            throw pv3dtest::Failure(__FILE__, __LINE__, std::string("CHECK(" #condition ") failed: ") + (message));            \
    } while (0)

#define CHECK_OK(expression)                                                                                                   \
    do                                                                                                                         \
    {                                                                                                                          \
        const pv3d_status pv3d_status_ = (expression);                                                                         \
        if (pv3d_status_ != PV3D_OK)                                                                                           \
            throw pv3dtest::Failure(__FILE__, __LINE__, std::string(#expression " -> ") + pv3dtest::StatusText(pv3d_status_)); \
    } while (0)

#define CHECK_STATUS(expression, expected)                                                                                     \
    do                                                                                                                         \
    {                                                                                                                          \
        const pv3d_status pv3d_status_ = (expression);                                                                         \
        if (pv3d_status_ != (expected))                                                                                        \
            throw pv3dtest::Failure(__FILE__, __LINE__,                                                                        \
                                    std::string(#expression " -> ") + pv3dtest::StatusText(pv3d_status_) + ", expected " #expected); \
    } while (0)

#define CHECK_NEAR(actual, expected, tolerance)                                                                                \
    do                                                                                                                         \
    {                                                                                                                          \
        const double pv3d_a_ = static_cast<double>(actual);                                                                    \
        const double pv3d_e_ = static_cast<double>(expected);                                                                  \
        if (!(std::abs(pv3d_a_ - pv3d_e_) <= (tolerance)))                                                                     \
            throw pv3dtest::Failure(__FILE__, __LINE__,                                                                        \
                                    std::string("CHECK_NEAR(" #actual ", " #expected ") failed: ") + std::to_string(pv3d_a_) + \
                                        " vs " + std::to_string(pv3d_e_));                                                     \
    } while (0)

#define SKIP_TEST(reason) throw pv3dtest::Skip(reason)
