# Configure-time shim used only by scripts/Build-3DDeps.ps1 when it configures OpenUSD (passed as Boost_DIR).
#
# OpenUSD v26.11.1 cmake/defaults/Packages.cmake still calls find_package(Boost REQUIRED) whenever
# PXR_ENABLE_OPENVDB_SUPPORT is ON. That call is a leftover from OpenVDB releases whose headers needed Boost.
# OpenVDB v14.0.0 has no Boost dependency, and no OpenUSD source compiled by this build includes a Boost header
# or links a Boost library (verified: the only boost/ include outside pxr/external/boost is PEGTL's optional
# boost::filesystem path, which is disabled). The variable Boost_INCLUDE_DIRS is only appended to hioOpenVDB's
# include path.
#
# This file therefore satisfies that check and nothing else: it provides no Boost headers, libraries or targets.
# If a future OpenUSD or OpenVDB release really needs Boost, compilation fails loudly instead of silently using it.

set(Boost_FOUND TRUE)
set(Boost_VERSION "0.0.0")
set(Boost_VERSION_STRING "0.0.0")
set(Boost_INCLUDE_DIRS "")
set(Boost_INCLUDE_DIR "")
set(Boost_LIBRARIES "")
set(Boost_LIBRARY_DIRS "")
