# SPDX-License-Identifier: GPL-3.0
# Copyright (C) 2026 IcedVodka
# Copyright (C) 2026 wentywenty
# Copyright (C) 2026 cwl
# Copyright (C) 2026 Guangxin YANG
# Copyright (C) 2026 Duanle

cmake_minimum_required(VERSION 3.16)

# Configured directly, this directory verifies the installed SDK by compiling
# a real public example. No separate consumer project or duplicate main needed.
if(CMAKE_SOURCE_DIR STREQUAL CMAKE_CURRENT_SOURCE_DIR)
    project(rphand_install_check LANGUAGES CXX)
    find_package(rphand CONFIG REQUIRED)
    add_executable(rphand_install_check ../examples/cpp/read_state.cpp)
    target_link_libraries(rphand_install_check PRIVATE rphand::rphand)
    enable_testing()
    add_test(NAME installed_sdk COMMAND rphand_install_check --help)
    return()
endif()

# One suite per module; none of these tests requires attached hardware.
# Keep tests beside the SDK DLL for Windows shared-library builds as well.
set(CMAKE_RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}")
foreach(test IN ITEMS transport session usb_drain)
    add_executable(rphand_${test} ${test}.cpp)
    target_include_directories(rphand_${test} PRIVATE ${PROJECT_SOURCE_DIR}/src)
    target_link_libraries(rphand_${test} PRIVATE rphand::rphand Threads::Threads)
    rphand_warnings(rphand_${test})
    add_test(NAME rphand_${test} COMMAND rphand_${test})
    set_tests_properties(rphand_${test} PROPERTIES TIMEOUT 20)
endforeach()

# Substitute the transport factory to exercise real Hand lifecycle behavior.
add_executable(rphand_hand_cleanup hand_cleanup.cpp
    ${PROJECT_SOURCE_DIR}/src/hand.cpp
    ${PROJECT_SOURCE_DIR}/src/rphand/protocol.cpp
    ${PROJECT_SOURCE_DIR}/src/rphand/session.cpp)
target_include_directories(rphand_hand_cleanup PRIVATE ${PROJECT_SOURCE_DIR}/include ${PROJECT_SOURCE_DIR}/src)
target_compile_features(rphand_hand_cleanup PRIVATE cxx_std_17)
target_link_libraries(rphand_hand_cleanup PRIVATE Threads::Threads)
rphand_warnings(rphand_hand_cleanup)
add_test(NAME rphand_hand_cleanup COMMAND rphand_hand_cleanup)
set_tests_properties(rphand_hand_cleanup PROPERTIES TIMEOUT 20)

if(CMAKE_SYSTEM_NAME STREQUAL "Linux")
    add_executable(rphand_socketcan test_socketcan.cpp)
    target_include_directories(rphand_socketcan PRIVATE ${PROJECT_SOURCE_DIR}/src)
    target_link_libraries(rphand_socketcan PRIVATE rphand::rphand Threads::Threads)
    rphand_warnings(rphand_socketcan)
    add_test(NAME rphand_socketcan COMMAND rphand_socketcan)
    add_test(NAME rphand_setup_socketcan COMMAND bash ${CMAKE_CURRENT_SOURCE_DIR}/test_setup_socketcan.sh)
    set_tests_properties(rphand_socketcan PROPERTIES TIMEOUT 20)
endif()

find_package(Python3 QUIET COMPONENTS Interpreter)
if(Python3_Interpreter_FOUND)
    # This executable links a fake Hand, so valid example arguments cannot open USB/CAN.
    add_executable(rphand_example_driver example_driver.cpp)
    target_include_directories(rphand_example_driver PRIVATE ${PROJECT_SOURCE_DIR}/include)
    target_compile_features(rphand_example_driver PRIVATE cxx_std_17)
    target_link_libraries(rphand_example_driver PRIVATE Threads::Threads)
    rphand_warnings(rphand_example_driver)
    add_test(NAME rphand_examples COMMAND ${Python3_EXECUTABLE}
        ${CMAKE_CURRENT_SOURCE_DIR}/test_python.py --examples $<TARGET_FILE:rphand_example_driver>)
    set_tests_properties(rphand_examples PROPERTIES TIMEOUT 30)
    add_test(NAME rphand_kinematics COMMAND ${Python3_EXECUTABLE} -B
        ${CMAKE_CURRENT_SOURCE_DIR}/test_kinematics.py)
    set_tests_properties(rphand_kinematics PROPERTIES TIMEOUT 20)
    if(CMAKE_SYSTEM_NAME STREQUAL "Linux")
        add_test(NAME rphand_ota COMMAND ${Python3_EXECUTABLE} -B
            ${CMAKE_CURRENT_SOURCE_DIR}/test_ota.py --lock-helper $<TARGET_FILE:rphand_transport>)
        set_tests_properties(rphand_ota PROPERTIES TIMEOUT 30)
        add_test(NAME rphand_feedback COMMAND ${Python3_EXECUTABLE} -B
            ${CMAKE_CURRENT_SOURCE_DIR}/test_feedback.py)
        set_tests_properties(rphand_feedback PROPERTIES TIMEOUT 20)
    endif()
else()
    message(STATUS "Python3 not found: skipping Python module tests")
endif()
