#include "update.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "esp_crt_bundle.h"
#include "esp_http_client.h"
#include "esp_log.h"
#include "esp_ota_ops.h"
#include "esp_random.h"
#include "esp_timer.h"
#include "events.h"
#include "freertos/FreeRTOS.h"
#include "freertos/task.h"
#include "link.h"
#include "psa/crypto.h"
#include "returning.h"
#include "store.h"

#define CHUNK 4096
// The server counts an update that is not back after an hour as failed.
#define LONGEST_US (50LL * 60 * 1000 * 1000)

typedef enum { DOWNLOAD_COMPLETE, DOWNLOAD_CUT, DOWNLOAD_GONE, DOWNLOAD_WRONG } download_t;

static struct {
    char url[STORE_SERVER_SIZE + sizeof "/updates/" + DEVICE_UUID_SIZE];
    char bearer[LINK_BEARER_SIZE];
    release_t release;
    const esp_partition_t *place;
    esp_ota_handle_t ota;
    psa_hash_operation_t hash;
    uint32_t received;
    uint8_t chunk[CHUNK];
} job;

// Reads on from where the last attempt ended.
static download_t download(void) {
    const esp_http_client_config_t config = {
        .url = job.url, .timeout_ms = 15 * 1000, .crt_bundle_attach = esp_crt_bundle_attach, .buffer_size = CHUNK,
        .disable_auto_redirect = true,  // the credential goes to this server alone
    };
    esp_http_client_handle_t http = esp_http_client_init(&config);
    if (http == NULL) return DOWNLOAD_CUT;
    char range[32];
    snprintf(range, sizeof range, "bytes=%lu-", (unsigned long)job.received);
    esp_http_client_set_header(http, "Authorization", job.bearer);
    esp_http_client_set_header(http, "Range", range);

    download_t end = DOWNLOAD_CUT;
    if (esp_http_client_open(http, 0) == ESP_OK && esp_http_client_fetch_headers(http) >= 0) {
        int status = esp_http_client_get_status_code(http);
        // 404: the rollout was stopped. 401 and 403: the link says what to do.
        if (status == 401 || status == 403 || status == 404) end = DOWNLOAD_GONE;
        if (status == 206 || (status == 200 && job.received == 0)) {
            int length;
            while ((length = esp_http_client_read(http, (char *)job.chunk, sizeof job.chunk)) > 0) {
                if (job.received + (uint32_t)length > job.release.size ||
                    psa_hash_update(&job.hash, job.chunk, (size_t)length) != PSA_SUCCESS ||
                    esp_ota_write(job.ota, job.chunk, (size_t)length) != ESP_OK) {
                    end = DOWNLOAD_WRONG;
                    break;
                }
                job.received += (uint32_t)length;
            }
            if (end == DOWNLOAD_CUT && job.received == job.release.size) end = DOWNLOAD_COMPLETE;
        }
        ESP_LOGI("update", "status %d, %lu of %lu bytes", status, (unsigned long)job.received, (unsigned long)job.release.size);
    }
    esp_http_client_cleanup(http);
    return end;
}

static download_t download_all(void) {
    int64_t begun = esp_timer_get_time();
    returns_t tries = {0};
    for (;;) {
        uint32_t before = job.received;
        download_t end = download();
        if (end != DOWNLOAD_CUT || esp_timer_get_time() - begun > LONGEST_US) return end;
        if (job.received != before) tries = (returns_t){0};
        returns_again(&tries, 0, esp_random());
        vTaskDelay(pdMS_TO_TICKS((uint32_t)tries.at));
    }
}

static bool is_the_image(void) {
    uint8_t digest[32];
    size_t length;
    return psa_hash_finish(&job.hash, digest, sizeof digest, &length) == PSA_SUCCESS &&
           memcmp(digest, job.release.sha256, sizeof digest) == 0;
}

static event_t install(void) {
    event_t failed = {.type = EVENT_UPDATE_FAILED};
    job.place = esp_ota_get_next_update_partition(NULL);
    if (job.place == NULL || job.release.size > job.place->size) {
        failed.reason = "There is no room for the image.";
        return failed;
    }
    // The flash is erased as it is written, so the link is served meanwhile.
    if (esp_ota_begin(job.place, OTA_WITH_SEQUENTIAL_WRITES, &job.ota) != ESP_OK) {
        failed.reason = "The flash cannot be written.";
        return failed;
    }
    job.hash = psa_hash_operation_init();
    psa_hash_setup(&job.hash, PSA_ALG_SHA_256);
    download_t end = download_all();
    if (end == DOWNLOAD_COMPLETE && is_the_image()) {
        // Checks what every ESP32 image has: that it is one, for this chip, and complete.
        if (esp_ota_end(job.ota) == ESP_OK) return (event_t){.type = EVENT_UPDATE_READY};
        failed.reason = "The image is not one for this chip.";
        return failed;
    }
    psa_hash_abort(&job.hash);
    esp_ota_abort(job.ota);
    // An image that could not be fetched says nothing about the release. The next offer begins again.
    if (end == DOWNLOAD_GONE || end == DOWNLOAD_CUT) return (event_t){.type = EVENT_UPDATE_GONE};
    failed.reason = "The image is not the one of the manifest.";
    return failed;
}

static void run(void *context) {
    (void)context;
    event_post(install());
    vTaskDelete(NULL);
}

bool update_begin(const char *server, const device_memory_t *memory, const char *id, const release_t *release) {
    snprintf(job.url, sizeof job.url, "%s/updates/%s", server, id);
    link_bearer(memory, job.bearer);
    job.release = *release;
    job.received = 0;
    return xTaskCreate(run, "update", 8 * 1024, NULL, tskIDLE_PRIORITY + 1, NULL) == pdPASS;
}

bool update_use(void) {
    return esp_ota_set_boot_partition(job.place) == ESP_OK;
}

bool update_is_trial(void) {
    esp_ota_img_states_t state;
    return esp_ota_get_state_partition(esp_ota_get_running_partition(), &state) == ESP_OK && state == ESP_OTA_IMG_PENDING_VERIFY;
}

void update_keep(void) {
    esp_ota_mark_app_valid_cancel_rollback();
}

void update_undo(void) {
    esp_ota_mark_app_invalid_rollback_and_reboot();
    esp_restart();  // there is no old one
}
