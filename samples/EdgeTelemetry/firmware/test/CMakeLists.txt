# The protocol part of the firmware against the vectors, without a chip: idf.py --preview set-target linux build
cmake_minimum_required(VERSION 3.22)
set(EXTRA_COMPONENT_DIRS "../components")
set(COMPONENTS main)
include($ENV{IDF_PATH}/tools/cmake/project.cmake)
project(device_test)
# mbedTLS and its port need each other in a circle, which the linker of a Linux host only follows when it is told what is missing.
if(CMAKE_HOST_SYSTEM_NAME STREQUAL "Linux")
    target_link_options(device_test.elf PRIVATE
                        "LINKER:-u,esp_mbedtls_mem_calloc,-u,esp_mbedtls_mem_free,-u,mbedtls_ms_time")
endif()
