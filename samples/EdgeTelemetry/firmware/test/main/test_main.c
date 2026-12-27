#include <stdlib.h>
#include <string.h>

#include "test.h"

const char *test_name = "";
int test_checks, test_failures;

cJSON *read_vectors(const char *file) {
    char path[1024];
    snprintf(path, sizeof path, "%s/%s", VECTORS, file);
    FILE *stream = fopen(path, "rb");
    if (stream == NULL) {
        printf("%s cannot be read.\n", path);
        exit(2);
    }
    static char text[256 * 1024];
    size_t length = fread(text, 1, sizeof text, stream);
    fclose(stream);
    cJSON *json = cJSON_ParseWithLength(text, length);
    if (json == NULL || length == sizeof text) {
        printf("%s is no JSON.\n", path);
        exit(2);
    }
    return json;
}

void app_main(void) {
    test_releases();
    test_vectors();
    test_device();
    printf("%d checks, %d failed\n", test_checks, test_failures);
    fflush(stdout);
    _Exit(test_failures == 0 ? 0 : 1);
}
