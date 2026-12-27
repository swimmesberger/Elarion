idf_component_register(
    SRCS "device.c" "pairing.c" "release.c" "returning.c"
    INCLUDE_DIRS "include"
    REQUIRES cjson
    PRIV_REQUIRES mbedtls)
target_compile_options(${COMPONENT_LIB} PRIVATE -Wall -Wextra -Werror)
