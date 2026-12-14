cmake_minimum_required(VERSION 3.20)
project(tqsdk_ctp_bridge VERSION 0.5.1 LANGUAGES CXX)

# Keep build artifacts at the workspace build root even when included via add_subdirectory.
set(CMAKE_LIBRARY_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}")
set(CMAKE_RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}")
set(CMAKE_ARCHIVE_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}")

set(CMAKE_CXX_STANDARD 23)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)
set(CMAKE_EXPORT_COMPILE_COMMANDS ON)

if(NOT CMAKE_BUILD_TYPE)
    set(CMAKE_BUILD_TYPE RelWithDebInfo)
endif()

find_package(nlohmann_json CONFIG REQUIRED)
option(TQSDK_BUILD_TESTS "Build CTP bridge ABI tests" ON)
if(TQSDK_BUILD_TESTS)
    find_package(GTest CONFIG REQUIRED)
endif()

set(CTP_ROOT "${CMAKE_CURRENT_SOURCE_DIR}/third_party/ctp" CACHE PATH "CTP SDK root")
if(EXISTS "${CTP_ROOT}/include/ThostFtdcTraderApi.h")
    set(CTP_INCLUDE_DIR "${CTP_ROOT}/include")
elseif(EXISTS "${CTP_ROOT}/ThostFtdcTraderApi.h")
    set(CTP_INCLUDE_DIR "${CTP_ROOT}")
else()
    message(FATAL_ERROR "CTP headers not found at ${CTP_ROOT}")
endif()

if(WIN32)
    set(CTP_TRADER_LIB "${CTP_ROOT}/lib/thosttraderapi_se.lib")
    set(CTP_MD_LIB "${CTP_ROOT}/lib/thostmduserapi_se.lib")
else()
    if(EXISTS "${CTP_ROOT}/lib/libthosttraderapi_se.so")
        set(CTP_TRADER_LIB "${CTP_ROOT}/lib/libthosttraderapi_se.so")
    else()
        set(CTP_TRADER_LIB "${CTP_ROOT}/thosttraderapi_se.so")
    endif()
    if(EXISTS "${CTP_ROOT}/lib/libthostmduserapi_se.so")
        set(CTP_MD_LIB "${CTP_ROOT}/lib/libthostmduserapi_se.so")
    else()
        set(CTP_MD_LIB "${CTP_ROOT}/thostmduserapi_se.so")
    endif()
endif()

function(tq_ctp_lib_name out_var lib_path)
    get_filename_component(name "${lib_path}" NAME)
    if(name MATCHES "^lib")
        set("${out_var}" "${name}" PARENT_SCOPE)
    else()
        set("${out_var}" "lib${name}" PARENT_SCOPE)
    endif()
endfunction()

tq_ctp_lib_name(CTP_TRADER_SONAME "${CTP_TRADER_LIB}")
tq_ctp_lib_name(CTP_MD_SONAME "${CTP_MD_LIB}")
set(CTP_LINK_DIR "${CMAKE_CURRENT_BINARY_DIR}/ctp-libs")
file(MAKE_DIRECTORY "${CTP_LINK_DIR}")
set(CTP_TRADER_LINK "${CTP_LINK_DIR}/${CTP_TRADER_SONAME}")
set(CTP_MD_LINK "${CTP_LINK_DIR}/${CTP_MD_SONAME}")
if(NOT EXISTS "${CTP_TRADER_LINK}")
    file(CREATE_LINK "${CTP_TRADER_LIB}" "${CTP_TRADER_LINK}" SYMBOLIC)
endif()
if(NOT EXISTS "${CTP_MD_LINK}")
    file(CREATE_LINK "${CTP_MD_LIB}" "${CTP_MD_LINK}" SYMBOLIC)
endif()

add_library(ctp_trader SHARED IMPORTED)
set_target_properties(ctp_trader PROPERTIES
    IMPORTED_LOCATION "${CTP_TRADER_LINK}"
    IMPORTED_NO_SONAME TRUE
    IMPORTED_SONAME "${CTP_TRADER_SONAME}"
    INTERFACE_INCLUDE_DIRECTORIES "${CTP_INCLUDE_DIR}")
add_library(ctp_md SHARED IMPORTED)
set_target_properties(ctp_md PROPERTIES
    IMPORTED_LOCATION "${CTP_MD_LINK}"
    IMPORTED_NO_SONAME TRUE
    IMPORTED_SONAME "${CTP_MD_SONAME}"
    INTERFACE_INCLUDE_DIRECTORIES "${CTP_INCLUDE_DIR}")

add_library(tqsdk_ctp_bridge SHARED src/ctp_bridge.cpp)
target_include_directories(tqsdk_ctp_bridge PUBLIC
    $<BUILD_INTERFACE:${CMAKE_CURRENT_SOURCE_DIR}/include>
    $<INSTALL_INTERFACE:include>
    ${CTP_INCLUDE_DIR})
target_link_libraries(tqsdk_ctp_bridge PRIVATE ctp_trader ctp_md nlohmann_json::nlohmann_json)
set_target_properties(tqsdk_ctp_bridge PROPERTIES
    VERSION ${PROJECT_VERSION}
    SOVERSION 0
    BUILD_RPATH "$ORIGIN"
    INSTALL_RPATH "$ORIGIN")
install(TARGETS tqsdk_ctp_bridge
    RUNTIME DESTINATION bin
    LIBRARY DESTINATION lib
    ARCHIVE DESTINATION lib)
install(FILES
    "${CTP_TRADER_LIB}"
    "${CTP_MD_LIB}"
    DESTINATION lib)
# The upstream CTP libraries are named thost*.so but the bridge's DT_NEEDED
# entries use libthost*.so. Install both spellings for loaders using lib/.
install(FILES "${CTP_TRADER_LIB}" DESTINATION lib RENAME "${CTP_TRADER_SONAME}")
install(FILES "${CTP_MD_LIB}" DESTINATION lib RENAME "${CTP_MD_SONAME}")
install(FILES include/tqsdk/ctp_bridge.h DESTINATION include/tqsdk)

if(TQSDK_BUILD_TESTS)
    enable_testing()
    add_executable(tqsdk_ctp_abi_tests tests/ctp_bridge_abi_test.cpp)
    target_include_directories(tqsdk_ctp_abi_tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
        ${CMAKE_CURRENT_SOURCE_DIR}/src
        ${CTP_INCLUDE_DIR})
    target_link_libraries(tqsdk_ctp_abi_tests PRIVATE tqsdk_ctp_bridge GTest::gtest_main)
    add_test(NAME CtpBridgeAbi COMMAND tqsdk_ctp_abi_tests)
endif()
