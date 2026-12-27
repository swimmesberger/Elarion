#include "wlan.h"

#include <string.h>

#include "esp_netif.h"
#include "esp_timer.h"
#include "esp_wifi.h"
#include "events.h"

#define AGAIN_US (5 * 1000 * 1000)

static esp_timer_handle_t again;

static void join(void *context) {
    (void)context;
    esp_wifi_connect();  // without a name it fails, until wlan_set
}

static void on_event(void *context, esp_event_base_t base, int32_t id, void *data) {
    (void)context, (void)data;
    if (base == IP_EVENT && id == IP_EVENT_STA_GOT_IP) event_post((event_t){.type = EVENT_WLAN_UP});
    if (base == WIFI_EVENT && id == WIFI_EVENT_STA_START) join(NULL);
    if (base == WIFI_EVENT && id == WIFI_EVENT_STA_DISCONNECTED) {
        event_post((event_t){.type = EVENT_WLAN_DOWN});
        esp_timer_start_once(again, AGAIN_US);
    }
}

void wlan_start(void) {
    ESP_ERROR_CHECK(esp_netif_init());
    ESP_ERROR_CHECK(esp_event_loop_create_default());
    esp_netif_create_default_wifi_sta();
    ESP_ERROR_CHECK(esp_timer_create(&(esp_timer_create_args_t){.callback = join, .name = "wlan"}, &again));
    wifi_init_config_t config = WIFI_INIT_CONFIG_DEFAULT();
    ESP_ERROR_CHECK(esp_wifi_init(&config));
    ESP_ERROR_CHECK(esp_event_handler_register(WIFI_EVENT, ESP_EVENT_ANY_ID, on_event, NULL));
    ESP_ERROR_CHECK(esp_event_handler_register(IP_EVENT, IP_EVENT_STA_GOT_IP, on_event, NULL));
    ESP_ERROR_CHECK(esp_wifi_set_mode(WIFI_MODE_STA));
    ESP_ERROR_CHECK(esp_wifi_start());
}

bool wlan_set(const char *name, const char *password) {
    wifi_config_t config = {0};
    if (strlen(name) > sizeof config.sta.ssid || strlen(password) > sizeof config.sta.password) return false;
    memcpy(config.sta.ssid, name, strlen(name));
    memcpy(config.sta.password, password, strlen(password));
    config.sta.threshold.authmode = password[0] == 0 ? WIFI_AUTH_OPEN : WIFI_AUTH_WPA2_PSK;
    if (esp_wifi_set_config(WIFI_IF_STA, &config) != ESP_OK) return false;
    // A lost network is joined again by the timer, with the new name; without one there is no loss to wait for.
    if (esp_wifi_disconnect() != ESP_OK) join(NULL);
    esp_timer_stop(again);
    esp_timer_start_once(again, 500 * 1000);
    return true;
}

int wlan_signal(void) {
    int signal;
    return esp_wifi_sta_get_rssi(&signal) == ESP_OK ? signal : 0;
}
