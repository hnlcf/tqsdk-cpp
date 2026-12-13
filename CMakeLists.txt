cmake_minimum_required(VERSION 3.20)
project(tqsdk_cpp VERSION 0.5.1 LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 23)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)
set(CMAKE_EXPORT_COMPILE_COMMANDS ON)

if(NOT CMAKE_BUILD_TYPE)
    set(CMAKE_BUILD_TYPE RelWithDebInfo)
endif()

file(MAKE_DIRECTORY "${CMAKE_CURRENT_BINARY_DIR}/generated/tqsdk")
file(WRITE "${CMAKE_CURRENT_BINARY_DIR}/generated/tqsdk/version.h"
"#pragma once\nnamespace tqsdk {\ninline constexpr const char* kVersion = \"0.5.1\";\ninline constexpr const char* kUserAgent = \"tqsdk-cpp/0.5.1\";\ninline constexpr const char* kNodeUserAgent = \"tqsdk-node/0.5.1\";\n}\n")

find_package(Boost CONFIG REQUIRED COMPONENTS asio beast)
find_package(OpenSSL CONFIG REQUIRED)
find_package(ZLIB REQUIRED)
find_package(magic_enum CONFIG REQUIRED)
find_package(nlohmann_json CONFIG REQUIRED)
find_package(tomlplusplus CONFIG REQUIRED)
find_package(spdlog CONFIG REQUIRED)
find_package(fmt CONFIG REQUIRED)
find_package(CLI11 CONFIG REQUIRED)

option(TQSDK_BUILD_TESTS "Build CTP tests" ON)
if(TQSDK_BUILD_TESTS)
    find_package(GTest CONFIG REQUIRED)
endif()

set(CTP_ROOT "${CMAKE_CURRENT_SOURCE_DIR}/third_party/ctp" CACHE PATH "CTP SDK root")
option(TQSDK_ENABLE_CTP "Build CTP bridge" ON)
if(NOT TQSDK_ENABLE_CTP)
    message(FATAL_ERROR "This branch is the CTP-only C++ tree; TQSDK_ENABLE_CTP must be ON")
endif()

if(EXISTS "${CTP_ROOT}/include/ThostFtdcTraderApi.h")
    set(CTP_INCLUDE_DIR "${CTP_ROOT}/include")
elseif(EXISTS "${CTP_ROOT}/ThostFtdcTraderApi.h")
    set(CTP_INCLUDE_DIR "${CTP_ROOT}")
else()
    message(FATAL_ERROR "CTP headers not found at ${CTP_ROOT}")
endif()

if(WIN32)
    set(CTP_TRADER_LIB "${CTP_ROOT}/lib/thosttraderapi_se.lib")
    set(CTP_MD_LIB     "${CTP_ROOT}/lib/thostmduserapi_se.lib")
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

set(TQSDK_COMMON_LIBS
    Boost::asio Boost::beast
    OpenSSL::SSL OpenSSL::Crypto
    magic_enum::magic_enum
    nlohmann_json::nlohmann_json
    tomlplusplus::tomlplusplus
    spdlog::spdlog fmt::fmt CLI11::CLI11)

function(tqsdk_pch target header)
    target_precompile_headers(${target} PRIVATE ${header})
    if(CMAKE_DISABLE_PRECOMPILE_HEADERS)
        target_compile_options(${target} PRIVATE
            "$<$<COMPILE_LANGUAGE:CXX>:-include;${CMAKE_CURRENT_SOURCE_DIR}/${header}>")
    endif()
endfunction()

add_library(tqsdk_ctp SHARED
    src/base/util/metrics.cpp
    src/base/util/log.cpp
    src/base/util/machine_id.cpp
    src/base/util/http_download.cpp
    src/base/trading/holiday_calendar.cpp
    src/base/core_anchor.cpp
    src/ipc/gateway_service.cpp
    src/gateway/ctp/ctp_td_gateway.cpp
    src/gateway/ctp/ctp_td_orders.cpp
    src/gateway/ctp/ctp_td_queries.cpp
    src/gateway/ctp/ctp_query_pipeline.cpp
    src/gateway/ctp/ctp_md_gateway.cpp
    src/gateway/ctp/ctp_task_queue.cpp
    src/gateway/ctp/ctp_order_store.cpp
    src/gateway/ctp/ctp_spi_impl.cpp
    src/gateway/ctp/ctp_account_service.cpp
)
target_include_directories(tqsdk_ctp PUBLIC
    $<BUILD_INTERFACE:${CMAKE_CURRENT_SOURCE_DIR}/include>
    $<BUILD_INTERFACE:${CMAKE_CURRENT_BINARY_DIR}/generated>
    $<INSTALL_INTERFACE:include>
    ${CTP_INCLUDE_DIR})
target_link_libraries(tqsdk_ctp PUBLIC ${TQSDK_COMMON_LIBS} PRIVATE ctp_trader ctp_md ZLIB::ZLIB)
target_compile_definitions(tqsdk_ctp PUBLIC SPDLOG_ACTIVE_LEVEL=SPDLOG_LEVEL_TRACE TQSDK_ENABLE_CTP=1)
tqsdk_pch(tqsdk_ctp include/tqsdk/base/pch.h)
set_target_properties(tqsdk_ctp PROPERTIES VERSION ${PROJECT_VERSION} SOVERSION 0 INSTALL_RPATH "$ORIGIN")

add_library(tqsdk_ctp_bridge SHARED tools/ctp_bridge/ctp_bridge.cpp)
target_include_directories(tqsdk_ctp_bridge PRIVATE ${CMAKE_CURRENT_SOURCE_DIR}/include)
target_link_libraries(tqsdk_ctp_bridge PRIVATE tqsdk_ctp)
set_target_properties(tqsdk_ctp_bridge PROPERTIES
    OUTPUT_NAME tqsdk_ctp_bridge
    VERSION ${PROJECT_VERSION}
    SOVERSION 0
    INSTALL_RPATH "$ORIGIN")
install(TARGETS tqsdk_ctp_bridge LIBRARY DESTINATION lib)

add_executable(tqsdk-ctp-shim tools/ctp_shim/main.cpp)
target_link_libraries(tqsdk-ctp-shim PRIVATE tqsdk_ctp)
set_target_properties(tqsdk-ctp-shim PROPERTIES INSTALL_RPATH "$ORIGIN")
install(TARGETS tqsdk-ctp-shim tqsdk_ctp RUNTIME DESTINATION bin LIBRARY DESTINATION lib)

if(TQSDK_BUILD_TESTS)
    enable_testing()
    add_executable(tqsdk_ctp_tests
        tests/main.cpp
        tests/gateway/ctp_mapping_test.cpp
        tests/gateway/ctp_query_pipeline_test.cpp
        tests/gateway/ctp_order_store_test.cpp
        tests/gateway/ctp_fault_injection_test.cpp
    )
    target_include_directories(tqsdk_ctp_tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
        ${CMAKE_CURRENT_SOURCE_DIR}/tests
        ${CMAKE_CURRENT_BINARY_DIR}/generated
        ${CTP_INCLUDE_DIR})
    target_link_libraries(tqsdk_ctp_tests PRIVATE tqsdk_ctp GTest::gtest)
    tqsdk_pch(tqsdk_ctp_tests tests/test_pch.h)
    add_test(NAME CtpTests COMMAND tqsdk_ctp_tests)
endif()
