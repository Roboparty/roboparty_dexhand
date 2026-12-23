# SPDX-License-Identifier: GPL-3.0
# Copyright (C) 2026 IcedVodka
# Copyright (C) 2026 wentywenty
# Copyright (C) 2026 cwl
# Copyright (C) 2026 Guangxin YANG
# Copyright (C) 2026 Duanle

cmake_minimum_required(VERSION 3.16)
file(READ "${CMAKE_CURRENT_SOURCE_DIR}/VERSION" RPHAND_VERSION)
string(STRIP "${RPHAND_VERSION}" RPHAND_VERSION)
project(rphand VERSION ${RPHAND_VERSION} LANGUAGES CXX)
if(NOT WIN32 AND NOT CMAKE_SYSTEM_NAME STREQUAL "Linux")
    message(FATAL_ERROR "rphand supports Linux and Windows")
endif()
include(GNUInstallDirs)
set(RPHAND_GIT_COMMIT "unknown")
set(RPHAND_GIT_DIRTY 0)
find_package(Git QUIET)
if(GIT_FOUND AND EXISTS "${CMAKE_CURRENT_SOURCE_DIR}/.git")
    execute_process(
        COMMAND "${GIT_EXECUTABLE}" rev-parse --short HEAD
        WORKING_DIRECTORY "${CMAKE_CURRENT_SOURCE_DIR}"
        RESULT_VARIABLE _rphand_git_rev_rc
        OUTPUT_VARIABLE _rphand_git_rev_out
        ERROR_QUIET
        OUTPUT_STRIP_TRAILING_WHITESPACE)
    if(_rphand_git_rev_rc EQUAL 0 AND NOT _rphand_git_rev_out STREQUAL "")
        set(RPHAND_GIT_COMMIT "${_rphand_git_rev_out}")
    endif()
    execute_process(
        COMMAND "${GIT_EXECUTABLE}" status --porcelain --untracked-files=no
        WORKING_DIRECTORY "${CMAKE_CURRENT_SOURCE_DIR}"
        RESULT_VARIABLE _rphand_git_status_rc
        OUTPUT_VARIABLE _rphand_git_status_out
        ERROR_QUIET
        OUTPUT_STRIP_TRAILING_WHITESPACE)
    if(_rphand_git_status_rc EQUAL 0 AND NOT _rphand_git_status_out STREQUAL "")
        set(RPHAND_GIT_DIRTY 1)
    endif()
endif()
set(RPHAND_TARGET_OS "${CMAKE_SYSTEM_NAME}")
if(NOT RPHAND_TARGET_OS)
    set(RPHAND_TARGET_OS "unknown")
endif()
set(RPHAND_TARGET_ARCH "${CMAKE_SYSTEM_PROCESSOR}")
if(NOT RPHAND_TARGET_ARCH)
    set(RPHAND_TARGET_ARCH "unknown")
endif()
set(RPHAND_BUILD_INFO_DEFS
    RPHAND_SDK_VERSION="${PROJECT_VERSION}"
    RPHAND_GIT_COMMIT="${RPHAND_GIT_COMMIT}"
    RPHAND_GIT_DIRTY=${RPHAND_GIT_DIRTY}
    RPHAND_TARGET_OS="${RPHAND_TARGET_OS}"
    RPHAND_TARGET_ARCH="${RPHAND_TARGET_ARCH}"
)
option(RPHAND_BUILD_PYTHON "Build Python bindings" OFF)
function(rphand_runtime target install_path)
    if(WIN32)
        return()
    endif()
    set_target_properties(${target} PROPERTIES
        BUILD_RPATH_USE_ORIGIN TRUE BUILD_RPATH "$ORIGIN/lib"
        INSTALL_RPATH "${install_path}")
    # Resolve packaged shared SDK builds relative to their consumers.
    target_link_options(${target} PRIVATE "-Wl,--disable-new-dtags")
endfunction()
function(rphand_warnings target)
    if(MSVC)
        target_compile_options(${target} PRIVATE /W4 /permissive- /utf-8 /fp:precise)
    else()
        target_compile_options(${target} PRIVATE -Wall -Wextra -Wpedantic -ffp-contract=off)
    endif()
endfunction()
find_package(Threads REQUIRED)
if(WIN32)
    set(RPHAND_TRANSPORT src/rphand/backends/gs_usb_winusb.cpp)
else()
    set(RPHAND_TRANSPORT src/rphand/backends/socketcan.cpp)
endif()
add_library(rphand src/hand.cpp src/rphand/transport.cpp ${RPHAND_TRANSPORT}
    src/rphand/protocol.cpp src/rphand/session.cpp)
set_target_properties(rphand PROPERTIES POSITION_INDEPENDENT_CODE ON EXPORT_NAME rphand
    WINDOWS_EXPORT_ALL_SYMBOLS ON)
add_library(rphand::rphand ALIAS rphand)
target_compile_features(rphand PUBLIC cxx_std_17)
target_compile_definitions(rphand PRIVATE ${RPHAND_BUILD_INFO_DEFS})
target_include_directories(rphand PUBLIC
    $<BUILD_INTERFACE:${CMAKE_CURRENT_SOURCE_DIR}/include>
    $<INSTALL_INTERFACE:include>
    PRIVATE "${CMAKE_CURRENT_SOURCE_DIR}/src")
target_link_libraries(rphand PRIVATE Threads::Threads)
if(WIN32)
    target_link_libraries(rphand PRIVATE winusb setupapi)
endif()
rphand_runtime(rphand "$ORIGIN")
rphand_warnings(rphand)

add_library(rphand_c SHARED src/c_api.cpp)
add_library(rphand::rphand_c ALIAS rphand_c)
set_target_properties(rphand_c PROPERTIES
    POSITION_INDEPENDENT_CODE ON
    C_VISIBILITY_PRESET hidden
    CXX_VISIBILITY_PRESET hidden
    VISIBILITY_INLINES_HIDDEN ON
    EXPORT_NAME rphand_c)
target_compile_features(rphand_c PUBLIC cxx_std_17)
target_compile_definitions(rphand_c PRIVATE
    RPHAND_C_EXPORTS
    ${RPHAND_BUILD_INFO_DEFS})
target_include_directories(rphand_c PUBLIC
    $<BUILD_INTERFACE:${CMAKE_CURRENT_SOURCE_DIR}/include>
    $<INSTALL_INTERFACE:include>)
target_link_libraries(rphand_c PRIVATE rphand::rphand Threads::Threads)
if(WIN32)
    target_link_libraries(rphand_c PRIVATE setupapi)
else()
    target_compile_options(rphand_c PRIVATE -fvisibility=hidden -fvisibility-inlines-hidden)
    target_link_options(rphand_c PRIVATE "-Wl,--exclude-libs,ALL")
endif()
rphand_runtime(rphand_c "$ORIGIN")
rphand_warnings(rphand_c)
# Diagnostic CLI tool (pure C++17, zero external deps).
option(RPHAND_BUILD_CLI "Build rphand-cli diagnostic command-line tool" ON)
if(RPHAND_BUILD_CLI)
    add_executable(rphand_cli tools/rphand_cli.cpp)
    set_target_properties(rphand_cli PROPERTIES OUTPUT_NAME rphand-cli)
    target_compile_features(rphand_cli PRIVATE cxx_std_17)
    target_link_libraries(rphand_cli PRIVATE rphand::rphand Threads::Threads)
    rphand_warnings(rphand_cli)
    rphand_runtime(rphand_cli "$ORIGIN/../${CMAKE_INSTALL_LIBDIR}")
    install(TARGETS rphand_cli RUNTIME DESTINATION ${CMAKE_INSTALL_BINDIR})
endif()
# Keep the original switch working for existing build scripts.
option(RPHAND_BUILD_DEMO "Build C++ examples (wave and state reader)" ON)
if(RPHAND_BUILD_DEMO)
    foreach(example IN ITEMS wave_demo read_state)
        add_executable(rphand_${example} examples/cpp/${example}.cpp)
        target_link_libraries(rphand_${example} PRIVATE rphand::rphand Threads::Threads)
        rphand_warnings(rphand_${example})
        rphand_runtime(rphand_${example} "$ORIGIN/../${CMAKE_INSTALL_LIBDIR}")
        install(TARGETS rphand_${example} RUNTIME DESTINATION ${CMAKE_INSTALL_BINDIR})
    endforeach()
endif()
install(TARGETS rphand rphand_c EXPORT rphandTargets ARCHIVE DESTINATION ${CMAKE_INSTALL_LIBDIR}
    LIBRARY DESTINATION ${CMAKE_INSTALL_LIBDIR} RUNTIME DESTINATION ${CMAKE_INSTALL_BINDIR})
install(DIRECTORY include/ DESTINATION ${CMAKE_INSTALL_INCLUDEDIR})
install(DIRECTORY firmware/ DESTINATION "${CMAKE_INSTALL_DATADIR}/rphand/firmware")
if(EXISTS "${CMAKE_CURRENT_SOURCE_DIR}/THIRD_PARTY_NOTICES.txt")
    install(FILES THIRD_PARTY_NOTICES.txt
        DESTINATION "${CMAKE_INSTALL_DATADIR}/rphand")
endif()
if(EXISTS "${CMAKE_CURRENT_SOURCE_DIR}/LICENSE")
    install(FILES LICENSE
        DESTINATION "${CMAKE_INSTALL_DATADIR}/rphand")
endif()
if(NOT WIN32)
    install(PROGRAMS scripts/ota.py DESTINATION "${CMAKE_INSTALL_BINDIR}" RENAME rphand-ota)
    if(EXISTS "${CMAKE_CURRENT_SOURCE_DIR}/packaging/udev/99-rphand-canfd.rules")
        install(FILES packaging/udev/99-rphand-canfd.rules
            DESTINATION "${CMAKE_INSTALL_DATADIR}/rphand/udev")
    endif()
endif()
include(CMakePackageConfigHelpers)
set(RPHAND_CMAKE_INSTALL_DIR "${CMAKE_INSTALL_LIBDIR}/cmake/rphand")
configure_package_config_file(cmake/rphandConfig.cmake.in
    "${CMAKE_CURRENT_BINARY_DIR}/rphandConfig.cmake"
    INSTALL_DESTINATION "${RPHAND_CMAKE_INSTALL_DIR}" PATH_VARS CMAKE_INSTALL_LIBDIR)
write_basic_package_version_file("${CMAKE_CURRENT_BINARY_DIR}/rphandConfigVersion.cmake"
    VERSION ${PROJECT_VERSION} COMPATIBILITY SameMajorVersion)
install(EXPORT rphandTargets NAMESPACE rphand:: DESTINATION "${RPHAND_CMAKE_INSTALL_DIR}")
install(FILES "${CMAKE_CURRENT_BINARY_DIR}/rphandConfig.cmake"
    "${CMAKE_CURRENT_BINARY_DIR}/rphandConfigVersion.cmake"
    DESTINATION "${RPHAND_CMAKE_INSTALL_DIR}")
option(RPHAND_BUILD_SMOKE "Legacy alias for RPHAND_BUILD_TESTS" OFF)
option(RPHAND_BUILD_TESTS "Build hardware-free regression tests" OFF)
if(RPHAND_BUILD_TESTS OR RPHAND_BUILD_SMOKE)
    enable_testing()
    add_subdirectory(tests)
    add_executable(rphand_c_api tests/test_c_api.cpp)
    set_target_properties(rphand_c_api PROPERTIES
        RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}")
    target_compile_features(rphand_c_api PRIVATE cxx_std_17)
    target_link_libraries(rphand_c_api PRIVATE rphand::rphand_c)
    rphand_warnings(rphand_c_api)
    rphand_runtime(rphand_c_api "$ORIGIN")
    add_test(NAME rphand_c_api COMMAND rphand_c_api)
    set_tests_properties(rphand_c_api PROPERTIES TIMEOUT 20)
endif()
if(RPHAND_BUILD_PYTHON)
    find_package(Python REQUIRED COMPONENTS Interpreter Development.Module)
    find_package(pybind11 CONFIG REQUIRED)
    pybind11_add_module(_core python/bindings.cpp)
    target_link_libraries(_core PRIVATE rphand::rphand)
    rphand_runtime(_core "$ORIGIN/lib")
    install(TARGETS _core LIBRARY DESTINATION rphand COMPONENT python
        RUNTIME DESTINATION rphand COMPONENT python)
    install(DIRECTORY python/rphand/
        DESTINATION rphand COMPONENT python
        FILES_MATCHING PATTERN "*.py" PATTERN "*.pyi" PATTERN "py.typed")
    if(BUILD_SHARED_LIBS)
        install(TARGETS rphand
            LIBRARY DESTINATION rphand/lib COMPONENT python
            RUNTIME DESTINATION rphand COMPONENT python)
    endif()
endif()
