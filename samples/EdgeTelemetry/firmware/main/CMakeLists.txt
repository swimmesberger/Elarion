# The public keys of your releases. Without the first file the firmware builds and refuses every release. CMake looks for them
# when it configures: after adding one, run idf.py reconfigure.
set(KEYS "")
foreach(KEY release-key.pub.pem spare-key.pub.pem)
    if(EXISTS "${CMAKE_CURRENT_LIST_DIR}/${KEY}")
        list(APPEND KEYS "${KEY}")
    endif()
endforeach()
if(NOT "release-key.pub.pem" IN_LIST KEYS AND NOT CMAKE_BUILD_EARLY_EXPANSION)
    message(WARNING "There is no main/release-key.pub.pem: this firmware will refuse every release.")
endif()

# QEMU has no radio.
set(NETWORK "wlan.c")
if(CONFIG_SENSOR_EMULATED_NETWORK)
    set(NETWORK "emulated.c")
endif()

idf_component_register(
    SRCS "main.c" "console.c" "light.c" "link.c" "readings.c" "store.c" "update.c" "${NETWORK}"
    INCLUDE_DIRS "."
    REQUIRES device app_update console esp_app_format esp_driver_gpio esp_eth esp_http_client esp_netif esp_timer esp_wifi
             espressif__esp_websocket_client mbedtls nvs_flash
    EMBED_TXTFILES ${KEYS})
target_compile_options(${COMPONENT_LIB} PRIVATE -Wall -Wextra -Werror)
target_compile_definitions(${COMPONENT_LIB} PRIVATE "SOFTWARE_NUMBER=${NUMBER}")
if("release-key.pub.pem" IN_LIST KEYS)
    target_compile_definitions(${COMPONENT_LIB} PRIVATE HAS_RELEASE_KEY)
endif()
if("spare-key.pub.pem" IN_LIST KEYS)
    target_compile_definitions(${COMPONENT_LIB} PRIVATE HAS_SPARE_KEY)
endif()
