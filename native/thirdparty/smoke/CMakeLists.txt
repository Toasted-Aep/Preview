# Acceptance smoke program for native/thirdparty/install (docs/M4-DESIGN.md section 2).
# Built and run by scripts/Build-3DDeps.ps1 -Steps smoke. It links the installed usd_ms and OpenVDB through
# ../cmake/Pv3dThirdParty.cmake (the same import the engine uses) and stages the runtime files next to the exe, so a
# run with only System32 on PATH proves the runtime DLL list is complete.
cmake_minimum_required(VERSION 3.26)
project(pv3d_thirdparty_smoke LANGUAGES CXX)

set(PV3D_THIRDPARTY_ROOT "${CMAKE_CURRENT_LIST_DIR}/../install" CACHE PATH "The native/thirdparty/install folder")
include("${CMAKE_CURRENT_LIST_DIR}/../cmake/Pv3dThirdParty.cmake")

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

add_executable(pv3d_thirdparty_smoke main.cpp)
target_compile_options(pv3d_thirdparty_smoke PRIVATE /W4 /permissive- /EHsc /guard:cf /Zc:__cplusplus /utf-8
    /external:anglebrackets /external:W0)
target_compile_definitions(pv3d_thirdparty_smoke PRIVATE NOMINMAX WIN32_LEAN_AND_MEAN _USE_MATH_DEFINES)
target_link_options(pv3d_thirdparty_smoke PRIVATE /guard:cf)
target_link_libraries(pv3d_thirdparty_smoke PRIVATE ${PV3D_USD_LIBRARIES} OpenVDB::openvdb)
target_include_directories(pv3d_thirdparty_smoke SYSTEM PRIVATE ${PV3D_USD_INCLUDE_DIRS})
pv3d_stage_thirdparty_runtime(pv3d_thirdparty_smoke)
