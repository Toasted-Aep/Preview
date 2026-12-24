# Imports the native third-party stack built by scripts/Build-3DDeps.ps1 into native/thirdparty/install
# (docs/M4-DESIGN.md section 2) and describes what has to ship next to a binary that links it.
#
# Usage (native/Preview3DEngine, native/thirdparty/smoke):
#   set(PV3D_THIRDPARTY_ROOT "<repo>/native/thirdparty/install")   # optional; this is the default
#   include("<repo>/native/thirdparty/cmake/Pv3dThirdParty.cmake")
#   target_link_libraries(<target> PRIVATE ${PV3D_USD_LIBRARIES} OpenVDB::openvdb)
#   pv3d_stage_thirdparty_runtime(<target>)   # optional post-build copy of the runtime files next to <target>
#
# Defines:
#   PV3D_USD_LIBRARIES            OpenUSD targets (all resolve to the monolithic usd_ms.dll)
#   PV3D_USD_INCLUDE_DIRS         OpenUSD include folder
#   PV3D_THIRDPARTY_RUNTIME_DLLS  every third-party DLL a binary linking usd_ms + openvdb loads at run time
#   PV3D_THIRDPARTY_VCRT_DLLS     the app-local MSVC runtime DLLs those DLLs import (VC++ 14.4x, x64)
#   PV3D_USD_RESOURCE_DIRS        plug-in resource trees; ship them merged as one "usd/" folder next to usd_ms.dll
#
# Runtime layout: usd_ms.dll finds "<folder of usd_ms.dll>/usd/" on its own (plugInfo.json "Includes" */resources/).
# Every plug-in of this build is compiled into usd_ms.dll ("LibraryPath": ""), so the tree holds only plugInfo.json,
# shaders, textures and schema files. A host may still register the folder explicitly with
# PlugRegistry::GetInstance().RegisterPlugins("<folder>/usd/") (idempotent).
#
# Two upstream export quirks are handled here so consumers do not have to:
#   - OpenUSD's pxrTargets.cmake references OpenGL::GL (garch) without a find_dependency(OpenGL);
#   - OpenVDB 14's shared target lists ZLIB::ZLIB in its link interface but its config only looks for zlib when the
#     static OpenVDB library is installed. zlib is static (zs.lib) and already linked into openvdb.dll.

include_guard(GLOBAL)

if(NOT DEFINED PV3D_THIRDPARTY_ROOT)
    set(PV3D_THIRDPARTY_ROOT "${CMAKE_CURRENT_LIST_DIR}/../install")
endif()
get_filename_component(PV3D_THIRDPARTY_ROOT "${PV3D_THIRDPARTY_ROOT}" ABSOLUTE)
if(NOT EXISTS "${PV3D_THIRDPARTY_ROOT}/pxrConfig.cmake" OR NOT EXISTS "${PV3D_THIRDPARTY_ROOT}/lib/usd_ms.dll")
    message(FATAL_ERROR "The native 3D stack is not installed in ${PV3D_THIRDPARTY_ROOT}; run scripts/Build-3DDeps.ps1 first.")
endif()

# Only the install tree may satisfy these packages.
list(PREPEND CMAKE_PREFIX_PATH "${PV3D_THIRDPARTY_ROOT}")
set(CMAKE_FIND_USE_PACKAGE_REGISTRY OFF)
set(CMAKE_FIND_USE_SYSTEM_PACKAGE_REGISTRY OFF)

find_package(OpenGL REQUIRED)

if(NOT TARGET ZLIB::ZLIB)
    add_library(ZLIB::ZLIB STATIC IMPORTED)
    set_target_properties(ZLIB::ZLIB PROPERTIES
        IMPORTED_LOCATION "${PV3D_THIRDPARTY_ROOT}/lib/zs.lib"
        INTERFACE_INCLUDE_DIRECTORIES "${PV3D_THIRDPARTY_ROOT}/include")
endif()

find_package(TBB 2021 CONFIG REQUIRED COMPONENTS tbb PATHS "${PV3D_THIRDPARTY_ROOT}/lib/cmake/TBB" NO_DEFAULT_PATH)
find_package(OpenSubdiv CONFIG REQUIRED PATHS "${PV3D_THIRDPARTY_ROOT}/lib/cmake/OpenSubdiv" NO_DEFAULT_PATH)
find_package(pxr CONFIG REQUIRED PATHS "${PV3D_THIRDPARTY_ROOT}" NO_DEFAULT_PATH)
find_package(OpenVDB CONFIG REQUIRED PATHS "${PV3D_THIRDPARTY_ROOT}/lib/cmake/OpenVDB" NO_DEFAULT_PATH)

set(PV3D_USD_LIBRARIES ${PXR_LIBRARIES})
set(PV3D_USD_INCLUDE_DIRS ${PXR_INCLUDE_DIRS})

# Verified with dumpbin /dependents: usd_ms.dll imports openvdb.dll and tbb12.dll; openvdb.dll imports tbb12.dll;
# tbb12.dll loads tbbmalloc.dll dynamically (scalable allocator, falls back to the CRT heap if it is absent).
# OpenSubdiv and zlib are static; blosc.dll is not imported (OpenVDB 14 vendors its Blosc/LZ4 codec).
set(PV3D_THIRDPARTY_RUNTIME_DLLS
    "${PV3D_THIRDPARTY_ROOT}/lib/usd_ms.dll"
    "${PV3D_THIRDPARTY_ROOT}/bin/openvdb.dll"
    "${PV3D_THIRDPARTY_ROOT}/bin/tbb12.dll"
    "${PV3D_THIRDPARTY_ROOT}/bin/tbbmalloc.dll")
set(PV3D_THIRDPARTY_VCRT_DLLS
    "${PV3D_THIRDPARTY_ROOT}/bin/msvcp140.dll"
    "${PV3D_THIRDPARTY_ROOT}/bin/vcruntime140.dll"
    "${PV3D_THIRDPARTY_ROOT}/bin/vcruntime140_1.dll")
set(PV3D_USD_RESOURCE_DIRS
    "${PV3D_THIRDPARTY_ROOT}/lib/usd"
    "${PV3D_THIRDPARTY_ROOT}/plugin/usd")
foreach(_pv3d_file IN LISTS PV3D_THIRDPARTY_RUNTIME_DLLS PV3D_THIRDPARTY_VCRT_DLLS PV3D_USD_RESOURCE_DIRS)
    if(NOT EXISTS "${_pv3d_file}")
        message(FATAL_ERROR "Pv3dThirdParty: ${_pv3d_file} is missing from the install tree.")
    endif()
endforeach()
unset(_pv3d_file)

# Copies the runtime DLLs (and, unless NO_VCRT, the MSVC runtime) next to <target> after every build and merges the
# OpenUSD resource trees into "<target folder>/usd/". The two trees never share a sub-folder; both top-level
# plugInfo.json files are the same "Includes" stub.
function(pv3d_stage_thirdparty_runtime target)
    cmake_parse_arguments(PARSE_ARGV 1 arg "NO_VCRT" "" "")
    set(dlls ${PV3D_THIRDPARTY_RUNTIME_DLLS})
    if(NOT arg_NO_VCRT)
        list(APPEND dlls ${PV3D_THIRDPARTY_VCRT_DLLS})
    endif()
    set(commands COMMAND "${CMAKE_COMMAND}" -E copy_if_different ${dlls} "$<TARGET_FILE_DIR:${target}>")
    foreach(dir IN LISTS PV3D_USD_RESOURCE_DIRS)
        list(APPEND commands COMMAND "${CMAKE_COMMAND}" -E copy_directory_if_different "${dir}" "$<TARGET_FILE_DIR:${target}>/usd")
    endforeach()
    add_custom_command(TARGET ${target} POST_BUILD ${commands} VERBATIM)
endfunction()
