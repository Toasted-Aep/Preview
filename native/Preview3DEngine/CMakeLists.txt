# Preview3DEngine.dll - the C ABI over OpenUSD 26.11 + OpenVDB 14 (docs/M4-DESIGN.md section 3).
#
# Configure/build (x64 Developer environment, see README.md):
#   cmake -S native/Preview3DEngine -B native/Preview3DEngine/build -G "Visual Studio 17 2022" -A x64
#   cmake --build native/Preview3DEngine/build --config Release
#   ctest --test-dir native/Preview3DEngine/build -C Release --output-on-failure
#   cmake --install native/Preview3DEngine/build --config Release      # -> native/Preview3DEngine/bin/win-x64
cmake_minimum_required(VERSION 3.26)
project(Preview3DEngine VERSION 1.0.0 LANGUAGES CXX RC)

if(NOT CMAKE_SIZEOF_VOID_P EQUAL 8 OR NOT MSVC)
    message(FATAL_ERROR "Preview3DEngine builds with MSVC for x64 only.")
endif()

set(PV3D_THIRDPARTY_ROOT "${CMAKE_CURRENT_LIST_DIR}/../thirdparty/install" CACHE PATH "The native/thirdparty/install folder")
include("${CMAKE_CURRENT_LIST_DIR}/../thirdparty/cmake/Pv3dThirdParty.cmake")

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreadedDLL")

if(CMAKE_INSTALL_PREFIX_INITIALIZED_TO_DEFAULT)
    set(CMAKE_INSTALL_PREFIX "${CMAKE_CURRENT_LIST_DIR}/bin/win-x64" CACHE PATH "Output layout consumed by the App" FORCE)
endif()

set(PV3D_COMMON_OPTIONS /W4 /permissive- /EHsc /guard:cf /Zc:__cplusplus /Zc:preprocessor /utf-8 /bigobj /MP /Zi
    /external:anglebrackets /external:W0)
# The last definition silences a C++20 deprecation raised inside OpenUSD's hd/dataSource.h (std::atomic_load on shared_ptr).
set(PV3D_COMMON_DEFINITIONS NOMINMAX WIN32_LEAN_AND_MEAN _USE_MATH_DEFINES _CRT_SECURE_NO_WARNINGS
    _SILENCE_CXX20_OLD_SHARED_PTR_ATOMIC_SUPPORT_DEPRECATION_WARNING)

# ---------------------------------------------------------------------------------------------------------------------
# The engine DLL
# ---------------------------------------------------------------------------------------------------------------------
add_library(Preview3DEngine SHARED
    include/pv3d.h
    src/internal.h
    src/undo.h
    src/common.cpp
    src/guard.cpp
    src/api_core.cpp
    src/undo.cpp
    src/extract.cpp
    src/extract_mesh.cpp
    src/extract_shading.cpp
    src/edit.cpp
    src/io.cpp
    src/author.cpp
    src/vdb.cpp
    src/storm.cpp
    src/stb_image_write_impl.cpp
    src/Preview3DEngine.rc)
target_include_directories(Preview3DEngine PUBLIC "${CMAKE_CURRENT_LIST_DIR}/include")
target_include_directories(Preview3DEngine SYSTEM PRIVATE ${PV3D_USD_INCLUDE_DIRS} "${PV3D_THIRDPARTY_ROOT}/include"
    "${CMAKE_CURRENT_LIST_DIR}/src/thirdparty")
target_compile_options(Preview3DEngine PRIVATE ${PV3D_COMMON_OPTIONS})
# MFB_*: package name used by OpenUSD's TF_REGISTRY_FUNCTION (the guard resolver's TfType registration).
target_compile_definitions(Preview3DEngine PRIVATE ${PV3D_COMMON_DEFINITIONS} PV3D_BUILDING_DLL
    MFB_PACKAGE_NAME=Preview3DEngine MFB_ALT_PACKAGE_NAME=Preview3DEngine MFB_PACKAGE_MODULE=Preview3DEngine)
target_link_options(Preview3DEngine PRIVATE /guard:cf /DEBUG:FULL /OPT:REF /OPT:ICF /INCREMENTAL:NO)
target_link_libraries(Preview3DEngine PRIVATE ${PV3D_USD_LIBRARIES} OpenVDB::openvdb OpenSubdiv::osdCPU_static OpenGL::GL)
set_target_properties(Preview3DEngine PROPERTIES OUTPUT_NAME "Preview3DEngine")

# The engine plug-in manifest (declares the guard resolver type for OpenUSD's plug-in registry).
set(PV3D_PLUGINFO "${CMAKE_CURRENT_BINARY_DIR}/pv3d/plugInfo.json")
configure_file("${CMAKE_CURRENT_LIST_DIR}/src/plugInfo.json.in" "${PV3D_PLUGINFO}" @ONLY)

# Notices: the third-party stack's licence texts plus the vendored stb_image_write notice.
set(PV3D_NOTICES "${CMAKE_CURRENT_BINARY_DIR}/THIRD-PARTY-NOTICES.txt")
file(READ "${PV3D_THIRDPARTY_ROOT}/../THIRD-PARTY-NOTICES.txt" _pv3d_stack_notices)
file(READ "${CMAKE_CURRENT_LIST_DIR}/src/thirdparty/NOTICE-stb.txt" _pv3d_stb_notice)
file(WRITE "${PV3D_NOTICES}" "Preview3DEngine.dll third-party notices\n\n${_pv3d_stack_notices}\n\n${_pv3d_stb_notice}")

# Runtime next to the DLL in the build tree (tests run from there): third-party DLLs, merged usd/ tree, pv3d/.
pv3d_stage_thirdparty_runtime(Preview3DEngine)
add_custom_command(TARGET Preview3DEngine POST_BUILD
    COMMAND "${CMAKE_COMMAND}" -E make_directory "$<TARGET_FILE_DIR:Preview3DEngine>/pv3d"
    COMMAND "${CMAKE_COMMAND}" -E copy_if_different "${PV3D_PLUGINFO}" "$<TARGET_FILE_DIR:Preview3DEngine>/pv3d/plugInfo.json"
    COMMAND "${CMAKE_COMMAND}" -E copy_if_different "${PV3D_NOTICES}" "$<TARGET_FILE_DIR:Preview3DEngine>/THIRD-PARTY-NOTICES.txt"
    VERBATIM)

# ---------------------------------------------------------------------------------------------------------------------
# The document check (run by the App before it opens a document in-process; see src/check_main.cpp)
# ---------------------------------------------------------------------------------------------------------------------
add_executable(Preview3DEngineCheck src/check_main.cpp)
target_link_libraries(Preview3DEngineCheck PRIVATE Preview3DEngine)
target_compile_options(Preview3DEngineCheck PRIVATE ${PV3D_COMMON_OPTIONS})
target_compile_definitions(Preview3DEngineCheck PRIVATE ${PV3D_COMMON_DEFINITIONS})
target_link_options(Preview3DEngineCheck PRIVATE /guard:cf /OPT:REF /OPT:ICF /INCREMENTAL:NO /SUBSYSTEM:WINDOWS /ENTRY:wmainCRTStartup)
set_target_properties(Preview3DEngineCheck PROPERTIES RUNTIME_OUTPUT_DIRECTORY "$<TARGET_FILE_DIR:Preview3DEngine>")

# ---------------------------------------------------------------------------------------------------------------------
# Native tests (CTest)
# ---------------------------------------------------------------------------------------------------------------------
enable_testing()
add_executable(pv3d_tests tests/main.cpp tests/hardening.cpp tests/vdb_fixture.cpp tests/test_framework.h tests/fixtures.h)
target_include_directories(pv3d_tests PRIVATE "${CMAKE_CURRENT_LIST_DIR}/src/thirdparty")
target_include_directories(pv3d_tests SYSTEM PRIVATE "${PV3D_THIRDPARTY_ROOT}/include")
target_link_libraries(pv3d_tests PRIVATE Preview3DEngine OpenVDB::openvdb OpenGL::GL d3d12 dxgi)
target_compile_options(pv3d_tests PRIVATE ${PV3D_COMMON_OPTIONS})
target_compile_definitions(pv3d_tests PRIVATE ${PV3D_COMMON_DEFINITIONS})
target_link_options(pv3d_tests PRIVATE /guard:cf /DEBUG:FULL)
set_target_properties(pv3d_tests PROPERTIES RUNTIME_OUTPUT_DIRECTORY "$<TARGET_FILE_DIR:Preview3DEngine>")
add_dependencies(pv3d_tests Preview3DEngine Preview3DEngineCheck)

set(PV3D_TEST_GROUPS abi open compose traverse extract materials skel instancer points edit undo save export usdz vdb guard author storm fuzz)
foreach(group IN LISTS PV3D_TEST_GROUPS)
    add_test(NAME pv3d.${group} COMMAND pv3d_tests --group ${group} --work "${CMAKE_CURRENT_BINARY_DIR}/testwork/${group}")
    set_tests_properties(pv3d.${group} PROPERTIES TIMEOUT 900 SKIP_RETURN_CODE 77)
endforeach()

# ---------------------------------------------------------------------------------------------------------------------
# Install = the App's runtime layout: native/Preview3DEngine/bin/win-x64
# ---------------------------------------------------------------------------------------------------------------------
install(FILES "$<TARGET_FILE:Preview3DEngine>" "$<TARGET_PDB_FILE:Preview3DEngine>" "$<TARGET_FILE:Preview3DEngineCheck>" DESTINATION .)
install(FILES ${PV3D_THIRDPARTY_RUNTIME_DLLS} ${PV3D_THIRDPARTY_VCRT_DLLS} DESTINATION .)
foreach(dir IN LISTS PV3D_USD_RESOURCE_DIRS)
    install(DIRECTORY "${dir}/" DESTINATION usd)
endforeach()
install(FILES "${PV3D_PLUGINFO}" DESTINATION pv3d)
install(FILES "${PV3D_NOTICES}" DESTINATION .)
install(FILES "${CMAKE_CURRENT_LIST_DIR}/include/pv3d.h" DESTINATION include)
