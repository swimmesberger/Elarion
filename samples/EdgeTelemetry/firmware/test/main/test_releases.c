// Each release of releases.json: whether the device installs it.
#include <stdlib.h>
#include <string.h>

#include "mbedtls/base64.h"
#include "psa/crypto.h"
#include "test.h"

// What main/update.c does with the image, chunk by chunk.
static bool is_the_image(const release_t *release, const uint8_t *image, size_t length) {
    uint8_t digest[32];
    size_t digest_length;
    return length == release->size &&
           psa_hash_compute(PSA_ALG_SHA_256, image, length, digest, sizeof digest, &digest_length) == PSA_SUCCESS &&
           memcmp(digest, release->sha256, sizeof digest) == 0;
}

static int installs;

static bool remember(void *context, const device_memory_t *memory) {
    (void)context, (void)memory;
    return true;
}

static void heard(void *context, int64_t time) {
    (void)context, (void)time;
}

static void update(void *context, const char *id, const release_t *release) {
    (void)context;
    CHECK(strcmp(id, "r1") == 0 && release->number == 15);
    installs++;
}

// Offers a release that fits to a device, with the answer to a report.
static void offer(device_t *device, const cJSON *vector) {
    device_set_status(device, cJSON_CreateObject());
    free(device_next(device, 1));
    cJSON *answer = cJSON_CreateObject();
    cJSON_AddNumberToObject(answer, "id", (double)device->last_id);
    cJSON *release = cJSON_AddObjectToObject(cJSON_AddObjectToObject(answer, "result"), "update");
    cJSON_AddStringToObject(release, "id", "r1");
    cJSON_AddStringToObject(release, "manifest", cJSON_GetObjectItem(vector, "manifest")->valuestring);
    cJSON_AddStringToObject(release, "signature", cJSON_GetObjectItem(vector, "signature")->valuestring);
    char *text = cJSON_PrintUnformatted(answer);
    CHECK(device_received(device, text, strlen(text)));
    free(text);
    cJSON_Delete(answer);
}

static void offers(const cJSON *vector, const char *const *keys) {
    test_name = "a release that is offered with each answer";
    static device_t device;
    const device_facts_t facts = {.kind = "greenhouse.valve", .software_version = "1.4.2", .software_number = 14,
                                  .hardware_model = "valve-r3", .restart_reason = "power-on", .public_keys = keys};
    const device_actions_t actions = {.remember = remember, .heard = heard, .update = update};
    device_init(&device, &facts, &actions, &(device_memory_t){.id = "a"});
    device_connected(&device);
    offer(&device, vector);
    offer(&device, vector);
    CHECK(installs == 1);  // it is on its way
    device_update_gone(&device);
    CHECK(device_next(&device, 1) == NULL);  // no failure to tell of
    offer(&device, vector);
    CHECK(installs == 2);
    device_update_failed(&device, "no room");
    char *text = device_next(&device, 1);
    CHECK(text != NULL && strstr(text, "\"update\":{\"id\":\"r1\",\"error\":\"no room\"}") != NULL);
    free(text);
    device_disconnected(&device);
    device_connected(&device);
    offer(&device, vector);
    CHECK(installs == 2);  // it said why not
    device_free(&device);
}

void test_releases(void) {
    cJSON *file = read_vectors("releases.json");
    const cJSON *device = cJSON_GetObjectItem(file, "device");
    const char *const keys[] = {cJSON_GetObjectItem(file, "publicKey")->valuestring, NULL};
    const char *encoded = cJSON_GetObjectItem(file, "image")->valuestring;
    static uint8_t image[64 * 1024];
    size_t length;
    CHECK(mbedtls_base64_decode(image, sizeof image, &length, (const uint8_t *)encoded, strlen(encoded)) == 0);

    int played = 0;
    const cJSON *vector;
    cJSON_ArrayForEach(vector, cJSON_GetObjectItem(file, "releases")) {
        test_name = cJSON_GetObjectItem(vector, "name")->valuestring;
        release_t release;
        const char *problem = release_check(
            cJSON_GetObjectItem(vector, "manifest")->valuestring, cJSON_GetObjectItem(vector, "signature")->valuestring, keys,
            cJSON_GetObjectItem(device, "kind")->valuestring, cJSON_GetObjectItem(device, "model")->valuestring,
            cJSON_GetObjectItem(device, "number")->valueint, &release);
        bool installs = problem == NULL && is_the_image(&release, image, length);
        CHECK(installs == cJSON_IsTrue(cJSON_GetObjectItem(vector, "installs")));
        played++;
    }
    test_name = "releases.json";
    CHECK(played > 25);
    offers(cJSON_GetArrayItem(cJSON_GetObjectItem(file, "releases"), 0), keys);
    cJSON_Delete(file);
}
