idf_component_register(SRCS "test_main.c" "test_vectors.c" "test_releases.c" "test_device.c" "../../main/readings.c"
                       INCLUDE_DIRS "../../main" REQUIRES device mbedtls)
target_compile_options(${COMPONENT_LIB} PRIVATE -Wall -Wextra -Werror)
get_filename_component(VECTORS "${CMAKE_CURRENT_LIST_DIR}/../../../../../tests/device-protocol" ABSOLUTE)
if(DEFINED ENV{DEVICE_VECTORS})
    set(VECTORS "$ENV{DEVICE_VECTORS}")
endif()
target_compile_definitions(${COMPONENT_LIB} PRIVATE "VECTORS=\"${VECTORS}\"")
