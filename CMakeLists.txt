cmake_minimum_required(VERSION 3.31)
project(NksTaskManager VERSION 0.2.30 LANGUAGES C CXX)
find_package(Git QUIET)
string(REPEAT "0" 40 nks_build_revision)
if(GIT_FOUND)
    execute_process(COMMAND "${GIT_EXECUTABLE}" rev-parse HEAD WORKING_DIRECTORY "${PROJECT_SOURCE_DIR}"
        RESULT_VARIABLE git_result OUTPUT_VARIABLE git_revision OUTPUT_STRIP_TRAILING_WHITESPACE ERROR_QUIET)
    string(LENGTH "${git_revision}" git_revision_length)
    if(git_result EQUAL 0 AND git_revision_length EQUAL 40 AND git_revision MATCHES "^[0-9a-fA-F]+$")
        set(nks_build_revision "${git_revision}")
        execute_process(COMMAND "${GIT_EXECUTABLE}" symbolic-ref --quiet HEAD WORKING_DIRECTORY "${PROJECT_SOURCE_DIR}"
            OUTPUT_VARIABLE git_ref OUTPUT_STRIP_TRAILING_WHITESPACE ERROR_QUIET)
        foreach(ref_name HEAD "${git_ref}")
            if(NOT ref_name STREQUAL "")
                execute_process(COMMAND "${GIT_EXECUTABLE}" rev-parse --git-path "${ref_name}" WORKING_DIRECTORY "${PROJECT_SOURCE_DIR}"
                    OUTPUT_VARIABLE ref_path OUTPUT_STRIP_TRAILING_WHITESPACE ERROR_QUIET)
                if(NOT ref_path STREQUAL "")
                    get_filename_component(ref_path "${ref_path}" ABSOLUTE BASE_DIR "${PROJECT_SOURCE_DIR}")
                    set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS "${ref_path}")
                endif()
            endif()
        endforeach()
    endif()
endif()
if(MSVC AND NOT MSVC_VERSION EQUAL 1944)
    message(FATAL_ERROR "This baseline requires the MSVC 14.44 toolset.")
endif()

if(NOT WIN32)
    message(FATAL_ERROR "NKS Task Manager targets Windows 10/11.")
endif()
if(NOT CMAKE_SIZEOF_VOID_P EQUAL 8)
    message(FATAL_ERROR "Build the main application for x64.")
endif()

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>DLL")
add_compile_definitions(UNICODE _UNICODE NOMINMAX WIN32_LEAN_AND_MEAN WINVER=0x0A00 _WIN32_WINNT=0x0A00)

set(NKS_BROKER_PUBLISHER_SPKI_SHA256 "" CACHE STRING "SHA-256 of the permitted broker publisher public key")
set(NKS_UPDATE_PUBLISHER_SPKI_SHA256 "" CACHE STRING "SHA-256 of the permitted update publisher public key")
foreach(pin_variable NKS_BROKER_PUBLISHER_SPKI_SHA256 NKS_UPDATE_PUBLISHER_SPKI_SHA256)
    if(NOT "${${pin_variable}}" STREQUAL "")
        string(LENGTH "${${pin_variable}}" pin_length)
        if(NOT pin_length EQUAL 64 OR NOT "${${pin_variable}}" MATCHES "^[0-9a-fA-F]+$")
            message(FATAL_ERROR "${pin_variable} must be empty or 64 hexadecimal characters.")
        endif()
    endif()
endforeach()

add_library(nks_native STATIC
    src/collectors/process_query.c
    src/collectors/process_parser.cpp
    src/collectors/session_query.cpp
    src/collectors/process_collector.cpp
    src/collectors/process_identity.cpp
    src/collectors/process_details.cpp
    src/collectors/process_memory.cpp
    src/collectors/process_handles.cpp
    src/collectors/file_users.cpp
    src/collectors/process_signature.cpp
    src/collectors/boot_identity.cpp
    src/collectors/processor_query.cpp
    src/collectors/memory_query.cpp
    src/core/process_sampler.cpp
    src/core/process_delta.cpp
    src/core/measurement.cpp
    src/core/resource.cpp
    src/core/hardware.cpp
    src/collectors/hardware_windows.cpp
    src/collectors/ups_hardware.cpp
    src/core/monitor.cpp
    src/core/collector_client.cpp
    src/collector_worker/snapshot_codec.cpp
    src/collector_worker/service_codec.cpp
    src/core/history_stream.cpp
    src/core/history_store.cpp
    src/core/history_store_files.cpp
    src/core/history_store_format.cpp
    src/core/history_store_reader.cpp
    src/core/process_events.cpp
    src/core/event_identity.cpp
    src/core/process_traffic.cpp
    src/collectors/etw_collector.cpp
    src/core/service.cpp
    src/core/service_monitor.cpp
    src/collectors/service_collector.cpp
    src/collectors/startup_items.cpp
    src/collectors/startup_backup.cpp
    src/collectors/backup_store.cpp
    src/collectors/service_backup.cpp
    src/collectors/pdh_counters.cpp
    src/collectors/resource_collector.cpp
    src/collectors/cpu_sensors.cpp
    src/collectors/gpu_telemetry.cpp
    src/collectors/battery_collector.cpp
    src/collectors/disk_telemetry.cpp
    src/collectors/device_guard.cpp
    src/core/taskmgr_replacement.cpp
)
target_include_directories(nks_native PUBLIC src)
target_include_directories(nks_native SYSTEM PRIVATE third_party/phnt/include)
target_compile_definitions(nks_native PRIVATE PHNT_VERSION=117)
target_link_libraries(nks_native PUBLIC ntdll psapi pdh iphlpapi setupapi cfgmgr32 dxgi dxguid uuid advapi32 gdi32 wintrust crypt32 bcrypt tdh ole32 oleaut32 taskschd winhttp rasapi32 wtsapi32 shell32)
target_compile_options(nks_native PRIVATE /W4 /WX /utf-8 $<$<COMPILE_LANGUAGE:CXX>:/permissive->)

add_library(nks-monitor SHARED src/interop/monitor_api.cpp src/interop/replacement_api.cpp src/interop/services_api.cpp src/interop/history_api.cpp src/interop/history_store_api.cpp src/interop/events_api.cpp src/interop/startup_api.cpp src/interop/backup_api.cpp)
target_include_directories(nks-monitor PUBLIC src)
target_compile_definitions(nks-monitor PRIVATE NKS_MONITOR_EXPORTS)
target_compile_options(nks-monitor PRIVATE /W4 /WX /utf-8 /permissive-)
target_link_libraries(nks-monitor PRIVATE nks_native)

add_executable(nks-sample src/app/sample_main.cpp)
target_link_libraries(nks-sample PRIVATE nks_native)
target_compile_options(nks-sample PRIVATE /W4 /WX /utf-8 /permissive-)

add_executable(nks-resource-sample src/app/resource_sample.cpp)
target_link_libraries(nks-resource-sample PRIVATE nks_native)
target_compile_options(nks-resource-sample PRIVATE /W4 /WX /utf-8 /permissive-)

add_executable(nks-icon-worker src/icon_worker/main.cpp)
target_link_libraries(nks-icon-worker PRIVATE nks_native shell32 ole32 gdi32)
target_compile_options(nks-icon-worker PRIVATE /W4 /WX /utf-8 /permissive-)
target_link_options(nks-icon-worker PRIVATE "/MANIFESTUAC:level='asInvoker' uiAccess='false'" /DEPENDENTLOADFLAG:0xA00 /ENTRY:mainCRTStartup)
# Long-lived pipe workers use the Windows subsystem: no console, so Windows starts no conhost.exe for each of them.
set_target_properties(nks-icon-worker PROPERTIES WIN32_EXECUTABLE TRUE)

add_executable(nks-details-worker src/details_worker/main.cpp src/collectors/process_applications.cpp)
target_link_libraries(nks-details-worker PRIVATE nks_native user32 dwmapi)
target_compile_options(nks-details-worker PRIVATE /W4 /WX /utf-8 /permissive-)
target_link_options(nks-details-worker PRIVATE "/MANIFESTUAC:level='asInvoker' uiAccess='false'" /DEPENDENTLOADFLAG:0xA00 /ENTRY:mainCRTStartup)
set_target_properties(nks-details-worker PROPERTIES WIN32_EXECUTABLE TRUE)

add_executable(nks-actions-worker src/actions_worker/main.cpp src/collectors/process_actions.cpp src/collectors/process_tree_actions.cpp src/collectors/process_cpu_sets.cpp)
target_include_directories(nks-actions-worker SYSTEM PRIVATE third_party/phnt/include)
target_compile_definitions(nks-actions-worker PRIVATE PHNT_VERSION=117)
target_link_libraries(nks-actions-worker PRIVATE nks_native user32)
target_compile_options(nks-actions-worker PRIVATE /W4 /WX /utf-8 /permissive-)
target_link_options(nks-actions-worker PRIVATE "/MANIFESTUAC:level='asInvoker' uiAccess='false'" /DEPENDENTLOADFLAG:0xA00)

add_executable(nks-elevation-broker
    src/elevation_broker/main.cpp
    src/elevation_broker/bridge.cpp
    src/elevation_broker/server.cpp
    src/elevation_broker/consent.cpp
    src/core/broker_trust.cpp
    src/core/broker_pipe.cpp
    src/collectors/process_actions.cpp
    src/collectors/process_tree_actions.cpp
    src/collectors/process_cpu_sets.cpp
)
target_include_directories(nks-elevation-broker SYSTEM PRIVATE third_party/phnt/include)
target_compile_definitions(nks-elevation-broker PRIVATE PHNT_VERSION=117
    NKS_BROKER_PUBLISHER_SPKI_SHA256="${NKS_BROKER_PUBLISHER_SPKI_SHA256}")
target_link_libraries(nks-elevation-broker PRIVATE nks_native user32 comctl32 shell32 ole32 wintrust crypt32 bcrypt advapi32)
target_compile_options(nks-elevation-broker PRIVATE /W4 /WX /utf-8 /permissive-)
target_link_options(nks-elevation-broker PRIVATE "/MANIFESTUAC:level='asInvoker' uiAccess='false'" /DEPENDENTLOADFLAG:0xA00)

add_executable(nks-update-worker
    src/update_worker/main.cpp
    src/update_worker/cache.cpp
    src/update_worker/journal.cpp
    src/update_worker/execute.cpp
    src/update_worker/scope.cpp
    src/update_worker/recovery.cpp
    src/update_worker/install.cpp
    src/update_worker/cleanup.cpp
    src/update_worker/cache_delete.cpp
    src/update_worker/verify.cpp
    src/update_worker/app.rc
    src/core/update_image.cpp
    src/core/broker_trust.cpp
    src/core/taskmgr_replacement.cpp
    src/collectors/process_identity.cpp
    src/collectors/boot_identity.cpp
)
set_property(TARGET nks-update-worker PROPERTY MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
target_include_directories(nks-update-worker PRIVATE src)
target_include_directories(nks-update-worker SYSTEM PRIVATE third_party/phnt/include)
target_compile_definitions(nks-update-worker PRIVATE PHNT_VERSION=117
    NKS_BROKER_PUBLISHER_SPKI_SHA256="${NKS_UPDATE_PUBLISHER_SPKI_SHA256}"
    NKS_UPDATE_PUBLISHER_SPKI_SHA256="${NKS_UPDATE_PUBLISHER_SPKI_SHA256}"
    NKS_UPDATE_PRODUCT_VERSION=L"${PROJECT_VERSION}+${nks_build_revision}"
    "NKS_UPDATE_FILE_VERSION=${PROJECT_VERSION_MAJOR},${PROJECT_VERSION_MINOR},${PROJECT_VERSION_PATCH},0")
target_compile_options(nks-update-worker PRIVATE /W4 /WX /utf-8 /permissive-)
target_link_options(nks-update-worker PRIVATE "/MANIFESTUAC:level='asInvoker' uiAccess='false'" /DEPENDENTLOADFLAG:0x800)
target_link_libraries(nks-update-worker PRIVATE ntdll advapi32 bcrypt crypt32 wintrust version shell32 ole32)

add_executable(nks-service-actions-worker
    src/service_actions_worker/main.cpp
    src/collectors/service_actions.cpp
    src/collectors/service_actions_plan.cpp
    src/collectors/service_actions_execute.cpp
)
target_link_libraries(nks-service-actions-worker PRIVATE nks_native)
target_compile_options(nks-service-actions-worker PRIVATE /W4 /WX /utf-8 /permissive-)
target_link_options(nks-service-actions-worker PRIVATE "/MANIFESTUAC:level='asInvoker' uiAccess='false'" /DEPENDENTLOADFLAG:0xA00)

add_executable(nks-dump-worker
    src/dump_worker/main.cpp
    src/collectors/process_dump.cpp
    src/collectors/process_dump_policy.cpp
    src/collectors/process_identity.cpp
    src/collectors/boot_identity.cpp
)
set_property(TARGET nks-dump-worker PROPERTY MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
target_include_directories(nks-dump-worker PRIVATE src)
target_include_directories(nks-dump-worker SYSTEM PRIVATE third_party/phnt/include)
target_compile_definitions(nks-dump-worker PRIVATE PHNT_VERSION=117)
target_compile_options(nks-dump-worker PRIVATE /W4 /WX /utf-8 /permissive-)
target_link_options(nks-dump-worker PRIVATE "/MANIFESTUAC:level='asInvoker' uiAccess='false'" /DEPENDENTLOADFLAG:0x800)
target_link_libraries(nks-dump-worker PRIVATE ntdll advapi32 bcrypt dbghelp)

add_executable(nks-collector-worker src/collector_worker/main.cpp)
target_link_libraries(nks-collector-worker PRIVATE nks_native)
target_compile_options(nks-collector-worker PRIVATE /W4 /WX /utf-8 /permissive-)
target_link_options(nks-collector-worker PRIVATE "/MANIFESTUAC:level='asInvoker' uiAccess='false'" /DEPENDENTLOADFLAG:0xA00 /ENTRY:wmainCRTStartup)
set_target_properties(nks-collector-worker PROPERTIES WIN32_EXECUTABLE TRUE)
add_dependencies(nks-monitor nks-collector-worker)

add_executable(nks-taskmgr WIN32 src/app/desktop_main.cpp src/app/app.rc src/ui/desktop.cpp src/ui/desktop_paint.cpp src/ui/history_view.cpp src/ui/control_paint.cpp src/ui/performance_paint.cpp src/ui/process_paint.cpp src/ui/process_table.cpp src/ui/process_table_changes.cpp src/ui/service_table.cpp src/ui/service_view.cpp src/ui/service_paint.cpp)
target_sources(nks-taskmgr PRIVATE src/ui/composition_renderer.cpp)
target_link_libraries(nks-taskmgr PRIVATE nks_native d2d1 dwrite dwmapi comctl32 uxtheme d3d11 dxgi dcomp)
target_compile_options(nks-taskmgr PRIVATE /W4 /WX /utf-8 /permissive-)
add_dependencies(nks-taskmgr nks-collector-worker)

include(CTest)
if(BUILD_TESTING)
    add_executable(nks-process-event-live-tests tests/process_event_live_tests.cpp)
    target_link_libraries(nks-process-event-live-tests PRIVATE nks-monitor advapi32 ws2_32)
    target_compile_options(nks-process-event-live-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_test(NAME process-events-live COMMAND nks-process-event-live-tests)
    set_tests_properties(process-events-live PROPERTIES TIMEOUT 30 RESOURCE_LOCK nks_etw_session)
    add_executable(nks-cpu-sensor-tests tests/cpu_sensor_tests.cpp)
    target_link_libraries(nks-cpu-sensor-tests PRIVATE nks_native ws2_32)
    target_compile_options(nks-cpu-sensor-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_test(NAME cpu-sensors COMMAND nks-cpu-sensor-tests)
    set_tests_properties(cpu-sensors PROPERTIES TIMEOUT 30 SKIP_RETURN_CODE 77 RESOURCE_LOCK cpu_sensor_http_8085)
    get_target_property(nks_update_test_sources nks-update-worker SOURCES)
    list(REMOVE_ITEM nks_update_test_sources src/update_worker/main.cpp src/update_worker/app.rc)
    add_executable(nks-update-cleanup-tests tests/update_cleanup_tests.cpp ${nks_update_test_sources})
    foreach(property INCLUDE_DIRECTORIES COMPILE_DEFINITIONS COMPILE_OPTIONS LINK_LIBRARIES LINK_OPTIONS MSVC_RUNTIME_LIBRARY)
        get_target_property(value nks-update-worker ${property})
        if(NOT value STREQUAL "value-NOTFOUND")
            set_property(TARGET nks-update-cleanup-tests PROPERTY ${property} "${value}")
        endif()
    endforeach()
    target_include_directories(nks-update-cleanup-tests SYSTEM PRIVATE third_party/phnt/include)
    add_test(NAME update-cleanup-retention COMMAND nks-update-cleanup-tests)
    set_tests_properties(update-cleanup-retention PROPERTIES TIMEOUT 20)
    # The setup check is built twice: without a publisher key, as every unsigned build is, and with an invented one.
    get_target_property(nks_update_verify_definitions nks-update-worker COMPILE_DEFINITIONS)
    list(FILTER nks_update_verify_definitions EXCLUDE REGEX "^NKS_(BROKER|UPDATE)_PUBLISHER_SPKI_SHA256=")
    string(REPEAT "1f" 32 nks_update_verify_pin)
    foreach(variant unpinned pinned)
        set(target nks-update-verify-${variant}-tests)
        add_executable(${target} tests/update_verify_tests.cpp ${nks_update_test_sources})
        foreach(property INCLUDE_DIRECTORIES COMPILE_OPTIONS LINK_LIBRARIES LINK_OPTIONS MSVC_RUNTIME_LIBRARY)
            get_target_property(value nks-update-worker ${property})
            if(NOT value STREQUAL "value-NOTFOUND")
                set_property(TARGET ${target} PROPERTY ${property} "${value}")
            endif()
        endforeach()
        set(pin "")
        if(variant STREQUAL "pinned")
            set(pin "${nks_update_verify_pin}")
        endif()
        set_property(TARGET ${target} PROPERTY COMPILE_DEFINITIONS "${nks_update_verify_definitions}")
        target_compile_definitions(${target} PRIVATE NKS_BROKER_PUBLISHER_SPKI_SHA256="${pin}" NKS_UPDATE_PUBLISHER_SPKI_SHA256="${pin}")
        target_include_directories(${target} SYSTEM PRIVATE third_party/phnt/include)
        # The checks start the worker that was built beside them.
        add_dependencies(${target} nks-update-worker)
        add_test(NAME update-verify-${variant} COMMAND ${target})
        set_tests_properties(update-verify-${variant} PROPERTIES TIMEOUT 20)
    endforeach()
    add_executable(nks-memory-query-tests tests/memory_query_tests.cpp)
    target_include_directories(nks-memory-query-tests SYSTEM PRIVATE third_party/phnt/include)
    target_compile_definitions(nks-memory-query-tests PRIVATE PHNT_VERSION=117)
    target_compile_options(nks-memory-query-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    target_link_libraries(nks-memory-query-tests PRIVATE nks_native)
    add_test(NAME memory-statistics COMMAND nks-memory-query-tests)
    add_executable(nks-icon-worker-tests tests/icon_worker_tests.cpp)
    target_link_libraries(nks-icon-worker-tests PRIVATE nks_native advapi32)
    target_compile_options(nks-icon-worker-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_dependencies(nks-icon-worker-tests nks-icon-worker)
    add_test(NAME icon-worker COMMAND nks-icon-worker-tests)
    set_tests_properties(icon-worker PROPERTIES TIMEOUT 15)
    add_executable(nks-process-handle-close-tests tests/process_handle_close_tests.cpp src/collectors/process_actions.cpp)
    target_include_directories(nks-process-handle-close-tests SYSTEM PRIVATE third_party/phnt/include)
    target_compile_definitions(nks-process-handle-close-tests PRIVATE PHNT_VERSION=117)
    target_link_libraries(nks-process-handle-close-tests PRIVATE nks_native user32 advapi32)
    target_compile_options(nks-process-handle-close-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_dependencies(nks-process-handle-close-tests nks-actions-worker)
    add_test(NAME process-handle-close COMMAND nks-process-handle-close-tests)
    set_tests_properties(process-handle-close PROPERTIES TIMEOUT 60)
    add_executable(nks-connection-close-tests tests/connection_close_tests.cpp src/collectors/process_actions.cpp)
    target_include_directories(nks-connection-close-tests SYSTEM PRIVATE third_party/phnt/include)
    target_compile_definitions(nks-connection-close-tests PRIVATE PHNT_VERSION=117)
    target_link_libraries(nks-connection-close-tests PRIVATE nks_native user32 advapi32 ws2_32)
    target_compile_options(nks-connection-close-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_dependencies(nks-connection-close-tests nks-actions-worker)
    # Closing a connection needs administrator rights; without them the test reports itself as skipped.
    add_test(NAME connection-close COMMAND nks-connection-close-tests)
    set_tests_properties(connection-close PROPERTIES TIMEOUT 30 SKIP_RETURN_CODE 77)
    add_executable(nks-process-priority-tests tests/process_priority_tests.cpp src/collectors/process_actions.cpp)
    target_include_directories(nks-process-priority-tests SYSTEM PRIVATE third_party/phnt/include)
    target_compile_definitions(nks-process-priority-tests PRIVATE PHNT_VERSION=117)
    target_link_libraries(nks-process-priority-tests PRIVATE nks_native user32 advapi32)
    target_compile_options(nks-process-priority-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_dependencies(nks-process-priority-tests nks-actions-worker)
    add_test(NAME process-priority COMMAND nks-process-priority-tests)
    set_tests_properties(process-priority PROPERTIES TIMEOUT 60)
    add_executable(nks-backup-tests tests/backup_tests.cpp)
    target_link_libraries(nks-backup-tests PRIVATE nks_native nks-monitor advapi32 shell32)
    target_compile_options(nks-backup-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_test(NAME backup COMMAND nks-backup-tests)
    set_tests_properties(backup PROPERTIES TIMEOUT 60)
    add_executable(nks-file-users-tests tests/file_users_tests.cpp)
    target_link_libraries(nks-file-users-tests PRIVATE nks_native advapi32)
    target_compile_options(nks-file-users-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_dependencies(nks-file-users-tests nks-details-worker)
    add_test(NAME file-users COMMAND nks-file-users-tests)
    set_tests_properties(file-users PROPERTIES TIMEOUT 120)
    add_executable(nks-boot-identity-tests tests/boot_identity_tests.cpp)
    target_include_directories(nks-boot-identity-tests SYSTEM PRIVATE third_party/phnt/include)
    target_compile_definitions(nks-boot-identity-tests PRIVATE PHNT_VERSION=117)
    target_link_libraries(nks-boot-identity-tests PRIVATE nks_native)
    target_compile_options(nks-boot-identity-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_test(NAME boot-identity COMMAND nks-boot-identity-tests)
    add_executable(nks-process-identity-match-tests tests/process_identity_match_tests.cpp)
    target_link_libraries(nks-process-identity-match-tests PRIVATE nks_native)
    target_compile_options(nks-process-identity-match-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_test(NAME process-identity-match COMMAND nks-process-identity-match-tests)
    add_executable(nks-taskmgr-replacement-tests tests/taskmgr_replacement_tests.cpp)
    target_link_libraries(nks-taskmgr-replacement-tests PRIVATE nks_native)
    target_compile_options(nks-taskmgr-replacement-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_test(NAME taskmgr-replacement COMMAND nks-taskmgr-replacement-tests)
    add_executable(nks-hardware-tests tests/hardware_tests.cpp)
    target_link_libraries(nks-hardware-tests PRIVATE nks_native)
    target_compile_options(nks-hardware-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_test(NAME hardware COMMAND nks-hardware-tests)
    add_executable(nks-processor-efficiency-tests tests/processor_efficiency_tests.cpp)
    target_link_libraries(nks-processor-efficiency-tests PRIVATE nks_native)
    target_compile_options(nks-processor-efficiency-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_test(NAME processor-efficiency COMMAND nks-processor-efficiency-tests)
    add_executable(nks-battery-tests tests/battery_tests.cpp)
    target_link_libraries(nks-battery-tests PRIVATE nks_native)
    target_compile_options(nks-battery-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_test(NAME battery COMMAND nks-battery-tests)
    set_tests_properties(battery PROPERTIES TIMEOUT 30)
    add_executable(nks-device-guard-tests tests/device_guard_tests.cpp)
    target_link_libraries(nks-device-guard-tests PRIVATE nks_native)
    target_compile_options(nks-device-guard-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_test(NAME device-guard COMMAND nks-device-guard-tests)
    set_tests_properties(device-guard PROPERTIES TIMEOUT 60)
    add_executable(nks-core-tests tests/core_tests.cpp)
    target_include_directories(nks-core-tests SYSTEM PRIVATE third_party/phnt/include)
    target_compile_definitions(nks-core-tests PRIVATE PHNT_VERSION=117)
    target_compile_options(nks-core-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    target_link_libraries(nks-core-tests PRIVATE nks_native)
    add_test(NAME core COMMAND nks-core-tests)
    add_executable(nks-process-sampler-reuse-tests tests/process_sampler_reuse_tests.cpp)
    target_link_libraries(nks-process-sampler-reuse-tests PRIVATE nks_native)
    target_compile_options(nks-process-sampler-reuse-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_test(NAME process-sampler-reuse COMMAND nks-process-sampler-reuse-tests)
    add_executable(nks-process-traffic-tests tests/process_traffic_tests.cpp)
    target_link_libraries(nks-process-traffic-tests PRIVATE nks_native)
    target_compile_options(nks-process-traffic-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_test(NAME process-traffic COMMAND nks-process-traffic-tests)
    add_library(nks-traffic-test-api SHARED EXCLUDE_FROM_ALL tests/traffic_abi_native.cpp)
    target_compile_definitions(nks-traffic-test-api PRIVATE NKS_MONITOR_EXPORTS)
    target_compile_options(nks-traffic-test-api PRIVATE /W4 /WX /utf-8 /permissive-)
    target_link_libraries(nks-traffic-test-api PRIVATE nks_native)
    add_executable(nks-collector-live-tests tests/collector_live_tests.cpp)
    target_link_libraries(nks-collector-live-tests PRIVATE nks_native ws2_32 d3d11 d3dcompiler)
    target_compile_options(nks-collector-live-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_test(NAME collector-live COMMAND nks-collector-live-tests)
    set_tests_properties(collector-live PROPERTIES TIMEOUT 30)
    add_test(NAME live-sampling COMMAND nks-sample --verify)
    set_tests_properties(live-sampling PROPERTIES TIMEOUT 20)
    add_executable(nks-resource-tests tests/resource_tests.cpp)
    target_link_libraries(nks-resource-tests PRIVATE nks_native)
    target_compile_options(nks-resource-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_test(NAME resource-calculations COMMAND nks-resource-tests)
    add_executable(nks-network-transfer-tests tests/network_transfer_tests.cpp)
    target_link_libraries(nks-network-transfer-tests PRIVATE nks_native)
    target_compile_options(nks-network-transfer-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_test(NAME network-transfer-totals COMMAND nks-network-transfer-tests)
    add_executable(nks-session-tests tests/session_tests.cpp)
    target_link_libraries(nks-session-tests PRIVATE nks_native)
    target_compile_options(nks-session-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_test(NAME sessions COMMAND nks-session-tests)
    add_executable(nks-resource-perf-tests tests/resource_perf_tests.cpp)
    target_link_libraries(nks-resource-perf-tests PRIVATE nks_native)
    target_compile_options(nks-resource-perf-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_test(NAME resource-presentation-reuse COMMAND nks-resource-perf-tests)
    add_test(NAME live-resources COMMAND nks-resource-sample)
    set_tests_properties(live-resources PROPERTIES TIMEOUT 20)
    add_executable(nks-process-view-tests tests/process_view_tests.cpp src/ui/process_table.cpp src/ui/process_table_changes.cpp)
    target_link_libraries(nks-process-view-tests PRIVATE nks_native comctl32 uxtheme)
    target_compile_options(nks-process-view-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_test(NAME process-view COMMAND nks-process-view-tests)
    add_executable(nks-monitor-tests tests/monitor_tests.cpp)
    target_link_libraries(nks-monitor-tests PRIVATE nks_native)
    target_compile_options(nks-monitor-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_test(NAME monitor COMMAND nks-monitor-tests)
    set_tests_properties(monitor PROPERTIES TIMEOUT 70)
    add_executable(nks-collector-recovery-tests tests/collector_recovery_tests.cpp)
    target_include_directories(nks-collector-recovery-tests SYSTEM PRIVATE third_party/phnt/include)
    target_compile_definitions(nks-collector-recovery-tests PRIVATE PHNT_VERSION=117)
    target_link_libraries(nks-collector-recovery-tests PRIVATE nks_native)
    target_compile_options(nks-collector-recovery-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_dependencies(nks-collector-recovery-tests nks-collector-worker)
    add_test(NAME collector-recovery COMMAND nks-collector-recovery-tests)
    set_tests_properties(collector-recovery PROPERTIES TIMEOUT 120)
    add_executable(nks-collector-wire-tests tests/collector_wire_tests.cpp)
    target_include_directories(nks-collector-wire-tests PRIVATE src)
    target_link_libraries(nks-collector-wire-tests PRIVATE nks_native)
    target_compile_options(nks-collector-wire-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_test(NAME collector-wire COMMAND nks-collector-wire-tests)
    set_tests_properties(collector-wire PROPERTIES TIMEOUT 20)
    add_executable(nks-collector-client-reuse-tests tests/collector_client_reuse_tests.cpp)
    target_link_libraries(nks-collector-client-reuse-tests PRIVATE nks_native)
    target_compile_options(nks-collector-client-reuse-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_dependencies(nks-collector-client-reuse-tests nks-collector-worker)
    add_test(NAME collector-client-reuse COMMAND nks-collector-client-reuse-tests)
    set_tests_properties(collector-client-reuse PROPERTIES TIMEOUT 60)
    add_executable(nks-network-interface-tests tests/network_interface_tests.cpp)
    target_include_directories(nks-network-interface-tests PRIVATE src)
    target_link_libraries(nks-network-interface-tests PRIVATE ntdll)
    target_compile_options(nks-network-interface-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_test(NAME network-interface COMMAND nks-network-interface-tests)
    set_tests_properties(network-interface PROPERTIES TIMEOUT 60)
    add_executable(nks-history-stream-tests tests/history_stream_tests.cpp)
    target_link_libraries(nks-history-stream-tests PRIVATE nks_native)
    target_compile_options(nks-history-stream-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_test(NAME history-stream COMMAND nks-history-stream-tests)
    add_executable(nks-history-store-tests tests/history_store_tests.cpp)
    target_link_libraries(nks-history-store-tests PRIVATE nks_native)
    target_compile_options(nks-history-store-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_test(NAME history-store COMMAND nks-history-store-tests)
    set_tests_properties(history-store PROPERTIES TIMEOUT 300)
    add_executable(nks-api-tests tests/api_tests.cpp tests/c_api_header.c)
    set_target_properties(nks-api-tests PROPERTIES C_STANDARD 17)
    target_link_libraries(nks-api-tests PRIVATE nks-monitor)
    target_compile_options(nks-api-tests PRIVATE /W4 /WX /utf-8 $<$<COMPILE_LANGUAGE:CXX>:/permissive->)
    add_test(NAME monitor-c-api COMMAND nks-api-tests)
    set_tests_properties(monitor-c-api PROPERTIES TIMEOUT 20)
    add_executable(nks-service-api-tests tests/service_api_tests.cpp tests/c_api_header.c)
    set_target_properties(nks-service-api-tests PROPERTIES C_STANDARD 17)
    target_link_libraries(nks-service-api-tests PRIVATE nks-monitor)
    target_compile_options(nks-service-api-tests PRIVATE /W4 /WX /utf-8 $<$<COMPILE_LANGUAGE:CXX>:/permissive->)
    add_test(NAME services-c-api COMMAND nks-service-api-tests)
    set_tests_properties(services-c-api PROPERTIES TIMEOUT 20)
    add_executable(nks-service-tests tests/service_tests.cpp)
    target_link_libraries(nks-service-tests PRIVATE nks_native)
    target_compile_options(nks-service-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_test(NAME services COMMAND nks-service-tests)
    set_tests_properties(services PROPERTIES TIMEOUT 20)
    add_executable(nks-service-view-tests tests/service_view_tests.cpp src/ui/service_table.cpp)
    target_link_libraries(nks-service-view-tests PRIVATE nks_native comctl32 uxtheme)
    target_compile_options(nks-service-view-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_test(NAME service-view COMMAND nks-service-view-tests)
    add_executable(nks-startup-items-tests tests/startup_items_tests.cpp src/collectors/process_applications.cpp)
    target_link_libraries(nks-startup-items-tests PRIVATE nks_native user32 dwmapi)
    target_compile_options(nks-startup-items-tests PRIVATE /W4 /WX /utf-8 /permissive-)
    add_test(NAME startup-items COMMAND nks-startup-items-tests)
    set_tests_properties(startup-items PROPERTIES TIMEOUT 30)
    find_program(NKS_PWSH pwsh)
    if(NKS_PWSH)
        add_test(NAME script-gates COMMAND ${NKS_PWSH} -NoProfile -File ${CMAKE_SOURCE_DIR}/tests/script_gates_tests.ps1 -Root ${CMAKE_SOURCE_DIR})
        set_tests_properties(script-gates PROPERTIES TIMEOUT 120)
    endif()
endif()

add_executable(nks-collect-bench benchmarks/collect_bench.cpp)
target_link_libraries(nks-collect-bench PRIVATE nks_native)
target_compile_options(nks-collect-bench PRIVATE /W4 /WX /utf-8 /permissive-)

# Measurement tools of the F281 package; built only on request: cmake --build build/msvc --target nks-ui-latency nks-source-bench
add_executable(nks-ui-latency EXCLUDE_FROM_ALL benchmarks/ui_latency.cpp)
target_link_libraries(nks-ui-latency PRIVATE d3d11 dxgi dwmapi windowsapp user32)
target_compile_options(nks-ui-latency PRIVATE /W4 /WX /utf-8 /permissive-)
set_property(TARGET nks-ui-latency PROPERTY MSVC_RUNTIME_LIBRARY "MultiThreaded")
add_executable(nks-source-bench EXCLUDE_FROM_ALL benchmarks/source_bench.cpp)
target_link_libraries(nks-source-bench PRIVATE nks_native iphlpapi ws2_32)
target_compile_options(nks-source-bench PRIVATE /W4 /WX /utf-8 /permissive-)
