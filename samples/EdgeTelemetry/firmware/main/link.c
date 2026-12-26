#include "link.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "esp_crt_bundle.h"
#include "esp_http_client.h"
#include "esp_log.h"
#include "esp_websocket_client.h"
#include "events.h"
#include "store.h"

#define SUBPROTOCOL "elarion.device.v1"
#define MESSAGE_MAX (16 * 1024)  // the server may send more; this device has no use for it
#define SEND_TIMEOUT pdMS_TO_TICKS(10 * 1000)

enum { TEXT = 1, CLOSE = 8 };  // opcodes of RFC 6455

static esp_websocket_client_handle_t client;
static char *message;  // what arrived of the message so far; only the client's task uses it

void link_bearer(const device_memory_t *memory, char bearer[LINK_BEARER_SIZE]) {
    snprintf(bearer, LINK_BEARER_SIZE, "Bearer %s.%s", memory->id, memory->token);
}

// A message is one frame, and a frame that is larger than the client's buffer arrives in pieces.
static void on_text(uint32_t number, const esp_websocket_event_data_t *data) {
    if (data->payload_len <= 0 || data->payload_len > MESSAGE_MAX) return;
    if (data->payload_offset == 0) {
        free(message);
        message = malloc((size_t)data->payload_len);
    }
    if (message == NULL) return;
    memcpy(message + data->payload_offset, data->data_ptr, (size_t)data->data_len);
    if (data->payload_offset + data->data_len < data->payload_len) return;
    event_post((event_t){.type = EVENT_LINK_TEXT, .link = number, .value = data->payload_len, .text = message});
    message = NULL;
}

static void on_event(void *context, esp_event_base_t base, int32_t id, void *event_data) {
    (void)base;
    uint32_t number = (uint32_t)(uintptr_t)context;
    const esp_websocket_event_data_t *data = event_data;
    if (id == WEBSOCKET_EVENT_CONNECTED) event_post((event_t){.type = EVENT_LINK_OPEN, .link = number});
    if (id == WEBSOCKET_EVENT_DATA && data->op_code == TEXT) on_text(number, data);
    // A link can end with several events; the first counts. The close frame comes before the others and says why.
    if (id == WEBSOCKET_EVENT_DATA && data->op_code == CLOSE) {
        int status = data->data_len >= 2 ? (uint8_t)data->data_ptr[0] << 8 | (uint8_t)data->data_ptr[1] : 0;
        event_post((event_t){.type = EVENT_LINK_ENDED, .link = number, .close_status = status});
    }
    if (id == WEBSOCKET_EVENT_DISCONNECTED || id == WEBSOCKET_EVENT_CLOSED)
        event_post((event_t){.type = EVENT_LINK_ENDED, .link = number,
                             .value = data->error_handle.esp_ws_handshake_status_code, .close_status = data->close_status_code});
}

bool link_open(uint32_t number, const char *server, const device_memory_t *memory) {
    char uri[STORE_SERVER_SIZE], bearer[LINK_BEARER_SIZE], header[sizeof "Authorization: \r\n" + LINK_BEARER_SIZE];
    snprintf(uri, sizeof uri, "ws%s", server + strlen("http"));  // https becomes wss
    link_bearer(memory, bearer);
    snprintf(header, sizeof header, "Authorization: %s\r\n", bearer);
    const esp_websocket_client_config_t config = {
        .uri = uri,
        .headers = header,
        .subprotocol = SUBPROTOCOL,
        .crt_bundle_attach = esp_crt_bundle_attach,
        .disable_auto_reconnect = true,  // returning.c says when
        // The server pings every 30 seconds and the client answers by itself. This is the other direction: a link on which
        // nothing comes back is gone.
        .ping_interval_sec = 30,
        .pingpong_timeout_sec = 60,
        .network_timeout_ms = 10 * 1000,
        .buffer_size = 2048,
        .task_stack = 6 * 1024,
    };
    client = esp_websocket_client_init(&config);
    if (client != NULL &&
        esp_websocket_register_events(client, WEBSOCKET_EVENT_ANY, on_event, (void *)(uintptr_t)number) == ESP_OK &&
        esp_websocket_client_start(client) == ESP_OK)
        return true;
    link_close();
    return false;
}

void link_close(void) {
    if (client == NULL) return;
    esp_websocket_client_destroy(client);  // waits for its task, so nothing is posted after this
    client = NULL;
    free(message);
    message = NULL;
}

bool link_send(const char *text) {
    int length = (int)strlen(text);
    return client != NULL && esp_websocket_client_send_text(client, text, length, SEND_TIMEOUT) == length;
}

char *link_post(const char *server, const char *text, size_t *length) {
    const esp_http_client_config_t config = {
        .url = server, .method = HTTP_METHOD_POST, .timeout_ms = 15 * 1000, .crt_bundle_attach = esp_crt_bundle_attach,
    };
    esp_http_client_handle_t http = esp_http_client_init(&config);
    if (http == NULL) return NULL;
    char *answer = NULL;
    int size = (int)strlen(text);
    if (esp_http_client_set_header(http, "Content-Type", "application/json") == ESP_OK &&
        esp_http_client_open(http, size) == ESP_OK && esp_http_client_write(http, text, size) == size &&
        esp_http_client_fetch_headers(http) >= 0 && (answer = malloc(MESSAGE_MAX)) != NULL) {
        int got = esp_http_client_read_response(http, answer, MESSAGE_MAX);
        *length = got > 0 ? (size_t)got : 0;
        ESP_LOGI("link", "the server answered %d", esp_http_client_get_status_code(http));
    }
    esp_http_client_cleanup(http);
    return answer;
}
