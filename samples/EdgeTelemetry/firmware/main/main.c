// The firmware of an edge.sensor: it measures its signal and its free memory, and is a device of the EdgeTelemetry sample.
//
// What the protocol asks for is in components/device. Here is what a chip adds: the network, the clock, the flash, and when.
#include <stdlib.h>
#include <string.h>

#include "device.h"
#include "esp_app_desc.h"
#include "esp_log.h"
#include "esp_mac.h"
#include "esp_random.h"
#include "esp_system.h"
#include "esp_task_wdt.h"
#include "esp_timer.h"
#include "events.h"
#include "console.h"
#include "freertos/FreeRTOS.h"
#include "freertos/queue.h"
#include "light.h"
#include "link.h"
#include "pairing.h"
#include "readings.h"
#include "returning.h"
#include "store.h"
#include "update.h"
#include "wlan.h"

#define KIND "edge.sensor"
#define MODEL "edge-" CONFIG_IDF_TARGET
#define SECOND 1000LL
#define ANSWER_WITHIN (30 * SECOND)
#define TRIAL (10 * 60 * SECOND)  // new firmware that was not answered by then is undone

static const char *const TAG = "sensor";

static QueueHandle_t events;
static device_t device;
static char server[STORE_SERVER_SIZE];

static bool has_wlan, is_open, is_trial;
static uint32_t link_number;
static returns_t links, pairings, calls;  // when each may be tried again
static int64_t answer_by;       // the message that was sent has its answer by then
static int64_t report_at;       // the next status
static int64_t measure_at;
static int interval;

static int64_t now(void) {
    return esp_timer_get_time() / 1000;
}

void event_post(event_t event) {
    if (xQueueSend(events, &event, pdMS_TO_TICKS(1000)) != pdTRUE) free(event.text);  // the link's silence tells
}

// ---------------------------------------------------------------------------------------------------------------------------
// What the server wants from the device

static cJSON *measured(void) {
    cJSON *status = cJSON_CreateObject();
    cJSON_AddNumberToObject(status, "signal", wlan_signal());
    cJSON_AddNumberToObject(status, "freeMemory", (double)esp_get_free_heap_size());
    return status;
}

static bool remember(void *context, const device_memory_t *memory) {
    (void)context;
    return store_write_memory(memory);
}

static void heard(void *context, int64_t time) {
    (void)context;
    readings_set_time(time, now());
    if (!is_trial) return;
    ESP_LOGI(TAG, "the server answered: this firmware stays");
    update_keep();
    is_trial = false;
}

static const char *configure(void *context, const cJSON *content) {
    (void)context;
    const cJSON *seconds = cJSON_GetObjectItemCaseSensitive(content, "intervalSeconds");
    if (!cJSON_IsNumber(seconds) || seconds->valueint < 1 || seconds->valueint > 24 * 3600)
        return "intervalSeconds is from 1 to 86400.";
    if (!store_write_interval(seconds->valueint)) return "The flash cannot be written.";
    interval = seconds->valueint;
    measure_at = now();
    return NULL;
}

static command_outcome_t run(void *context, const char *name, const cJSON *arguments) {
    (void)context;
    if (strcmp(name, "identify") != 0) return (command_outcome_t){.state = COMMAND_FAILED, .error = "The command is not known."};
    const cJSON *seconds = cJSON_GetObjectItemCaseSensitive(arguments, "seconds");
    if (!cJSON_IsNumber(seconds) || seconds->valueint < 1 || seconds->valueint > 300 || !light_blink(seconds->valueint))
        return (command_outcome_t){.state = COMMAND_FAILED, .error = "The light cannot blink that long."};
    return (command_outcome_t){.state = COMMAND_RUNNING};  // EVENT_LIGHT_DONE ends it
}

// What it measures now, for somebody who waits. It is the status, taken afresh.
static device_answer_t answer(void *context, const char *name, const cJSON *arguments) {
    (void)context, (void)arguments;
    if (strcmp(name, "sensor.read") != 0) return (device_answer_t){.is_unknown = true};
    return (device_answer_t){.result = measured()};
}

static void update(void *context, const char *id, const release_t *release) {
    (void)context;
    ESP_LOGI(TAG, "installing %s", release->version);
    if (!update_begin(server, &device.memory, id, release)) device_update_failed(&device, "There is no memory for the download.");
}

static void called(void *context, call_end_t end, const cJSON *result) {
    (void)context, (void)result;
    if (end == CALL_LATER) {
        returns_again(&calls, now(), esp_random());
        return;
    }
    calls = (returns_t){0};
    readings_done();  // what is refused would be refused again
}

static const device_actions_t actions = {
    .remember = remember, .heard = heard, .configure = configure, .run = run, .answer = answer, .update = update,
    .called = called,
};

// ---------------------------------------------------------------------------------------------------------------------------
// What the device is

#ifdef HAS_RELEASE_KEY
extern const char release_key[] asm("_binary_release_key_pub_pem_start");
#endif
#ifdef HAS_SPARE_KEY
extern const char spare_key[] asm("_binary_spare_key_pub_pem_start");
#endif

static const char *restart_reason(void) {
    switch (esp_reset_reason()) {
        case ESP_RST_POWERON: return "power-on";
        case ESP_RST_SW: return "software";
        case ESP_RST_PANIC: return "crash";
        case ESP_RST_INT_WDT:
        case ESP_RST_TASK_WDT:
        case ESP_RST_WDT: return "watchdog";
        case ESP_RST_BROWNOUT: return "brownout";
        default: return "other";
    }
}

static void begin(const device_memory_t *memory) {
    static const char *keys[3];
    int count = 0;
#ifdef HAS_RELEASE_KEY
    keys[count++] = release_key;
#endif
#ifdef HAS_SPARE_KEY
    keys[count++] = spare_key;
#endif
    keys[count] = NULL;
    const device_facts_t facts = {
        .kind = KIND, .software_version = esp_app_get_description()->version, .software_number = SOFTWARE_NUMBER,
        .hardware_model = MODEL, .restart_reason = restart_reason(), .public_keys = keys,
    };
    device_init(&device, &facts, &actions, memory);
}

static void set_status(void) {
    device_set_status(&device, measured());
}

static void tell_of_a_crash(void) {
    const char *reason = restart_reason();
    if (strcmp(reason, "crash") != 0 && strcmp(reason, "watchdog") != 0 && strcmp(reason, "brownout") != 0) return;
    char key[17];
    snprintf(key, sizeof key, "%08lx%08lx", (unsigned long)esp_random(), (unsigned long)esp_random());
    cJSON *entry = cJSON_CreateObject();
    cJSON_AddStringToObject(entry, "kind", "edge.restarted");
    cJSON_AddStringToObject(entry, "message", reason);
    cJSON_AddStringToObject(entry, "key", key);  // the same entry twice is stored once
    device_add_entry(&device, entry);
}

// ---------------------------------------------------------------------------------------------------------------------------
// The link

static void link_ended(returning_t returning) {
    returns_after(&links, returning, device.greeted, (uint32_t)device.reconnect_seconds, now(), esp_random());
    is_open = false;
    link_number++;
    link_close();
    device_disconnected(&device);
    if (returning == RETURN_PAIRED) ESP_LOGE(TAG, "the server does not know this device any more: pair it again");
    else if (returning == RETURN_NEVER) ESP_LOGE(TAG, "another device uses this credential: this one stays away until it is restarted");
    else if (returning == RETURN_LATER) ESP_LOGE(TAG, "this device is blocked");
    else ESP_LOGW(TAG, "no link, the next attempt in %lu s", (unsigned long)((links.at - now()) / SECOND));
}

static bool link_exists;  // or is being opened

static void end_link(returning_t returning) {
    if (link_exists) link_ended(returning);
    link_exists = false;
}

static void pair(const store_pairing_t *pairing) {
    uint8_t mac[6];
    char hardware_id[13], error[64], id[DEVICE_ID_SIZE];
    esp_efuse_mac_get_default(mac);
    for (int i = 0; i < 6; i++) snprintf(hardware_id + 2 * i, 3, "%02x", mac[i]);

    char *request = pairing_request(pairing->code, pairing->token, hardware_id);
    size_t length = 0;
    char *answer = link_post(server, request, &length);
    pairing_end_t end = answer == NULL ? PAIRING_LATER : pairing_answer(answer, length, id, error, sizeof error);
    free(request);
    free(answer);

    if (end == PAIRING_LATER) {
        returns_again(&pairings, now(), esp_random());
        ESP_LOGW(TAG, "pairing got no answer, it goes on by itself");
        return;
    }
    if (end == PAIRED) {
        // Another device from here on: what the old one was told does not hold for it, so it starts from the beginning.
        device_memory_t memory = {0};
        strcpy(memory.id, id);
        strcpy(memory.token, pairing->token);
        if (!store_write_memory(&memory)) {  // the same request is answered the same, after the next start as well
            returns_again(&pairings, now(), esp_random());
            return;
        }
        store_forget_pairing(pairing);
        ESP_LOGI(TAG, "paired as %s", id);
        end_link(RETURN_SOON);
        esp_restart();
    }
    ESP_LOGE(TAG, "the server refused to pair: %s", error);
    store_forget_pairing(pairing);
}

static void network_is_up(void) {
    // Everything in the building got its power back at the same moment, or its access point. A device that restarted
    // itself did so alone.
    static bool was_up;
    bool is_alone = !was_up && esp_reset_reason() == ESP_RST_SW;
    returns_with_network(&links, is_alone ? 0 : (uint32_t)device.reconnect_seconds, now(), esp_random());
    has_wlan = was_up = true;
}

// ---------------------------------------------------------------------------------------------------------------------------
// One task does it all

static void act_on(const event_t *event) {
    bool is_of_this_link = link_exists && event->link == link_number;
    switch (event->type) {
        case EVENT_WLAN_UP:
            network_is_up();
            break;
        case EVENT_WLAN_DOWN:
            has_wlan = false;
            end_link(RETURN_SOON);
            break;
        case EVENT_SETTINGS:
            store_read_server(server);
            pairings = (returns_t){0};
            break;
        case EVENT_LINK_OPEN:
            if (!is_of_this_link) break;
            is_open = true;
            device_connected(&device);
            set_status();  // in the hello
            break;
        case EVENT_LINK_TEXT:
            if (is_of_this_link && !device_received(&device, event->text, (size_t)event->value)) end_link(RETURN_SOON);
            break;
        case EVENT_LINK_ENDED:
            if (!is_of_this_link) break;
            if (event->close_status == 1009) readings_less();
            end_link(is_open ? returning_after_close(event->close_status) : returning_after_status(event->value));
            break;
        case EVENT_LIGHT_DONE:
            device_command_ended(&device, (command_outcome_t){.state = COMMAND_SUCCEEDED});
            break;
        case EVENT_UPDATE_READY:
            if (!update_use()) {
                device_update_failed(&device, "The new firmware cannot be started.");
                break;
            }
            device_update_starts(&device);
            esp_restart();
        case EVENT_UPDATE_GONE:
            device_update_gone(&device);
            break;
        case EVENT_UPDATE_FAILED:
            device_update_failed(&device, event->reason);
            break;
    }
    free(event->text);
}

static void measure(void) {
    if (now() < measure_at) return;
    measure_at = now() + interval * SECOND;
    readings_add("signal", wlan_signal(), now());
    readings_add("freeMemory", esp_get_free_heap_size(), now());
}

static void keep_link(void) {
    store_pairing_t pairing;
    if (!has_wlan || server[0] == 0) return;
    // Firmware on trial may have to give way to the old one, which would not know the new credential.
    if (!is_trial && returns_now(&pairings, now()) && store_read_pairing(&pairing)) pair(&pairing);
    if (!link_exists && device.memory.id[0] != 0 && returns_now(&links, now())) {
        link_exists = true;
        if (!link_open(++link_number, server, &device.memory)) end_link(RETURN_SOON);
    }
    if (is_open && device_waits(&device) && now() > answer_by) end_link(RETURN_SOON);
}

static void speak(void) {
    if (!is_open) return;
    if (now() >= report_at) {
        report_at = now() + device.report_seconds * SECOND * 3 / 4;  // at least this often
        set_status();
    }
    if (!device_calls(&device) && returns_now(&calls, now())) {
        cJSON *readings = readings_next();
        if (readings != NULL) device_call(&device, "telemetry.ingest", readings);
    }
    bool waited = device_waits(&device);  // what is sent then is the answer to a question, which gets none
    char *text = device_next(&device, now() / SECOND);
    if (text == NULL) return;
    if (!waited) answer_by = now() + ANSWER_WITHIN;
    if (!link_send(text)) end_link(RETURN_SOON);
    free(text);
}

void app_main(void) {
    events = xQueueCreate(16, sizeof(event_t));
    store_open();
    store_read_server(server);
    interval = store_read_interval();
    is_trial = update_is_trial();

    device_memory_t memory;
    store_read_memory(&memory);
    begin(&memory);
    tell_of_a_crash();
    light_init();
    wlan_start();
    console_start();
    ESP_LOGI(TAG, "version %s, number %d, %s", esp_app_get_description()->version, SOFTWARE_NUMBER, MODEL);

    ESP_ERROR_CHECK(esp_task_wdt_add(NULL));
    for (;;) {
        esp_task_wdt_reset();
        event_t event;
        if (xQueueReceive(events, &event, pdMS_TO_TICKS(1000)) == pdTRUE) act_on(&event);
        if (is_trial && now() > TRIAL) update_undo();
        measure();
        keep_link();
        speak();
    }
}
