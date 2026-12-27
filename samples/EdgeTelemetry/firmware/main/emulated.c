// The network of the emulator (QEMU), which has an Ethernet and no radio. It stands in for wlan.c when
// CONFIG_SENSOR_EMULATED_NETWORK is set, so that CI runs everything else as it is.
#include "wlan.h"

#include "esp_eth.h"
#include "esp_eth_mac_openeth.h"
#include "esp_event.h"
#include "esp_netif.h"
#include "events.h"

static void on_event(void *context, esp_event_base_t base, int32_t id, void *data) {
    (void)context, (void)data;
    if (base == IP_EVENT && id == IP_EVENT_ETH_GOT_IP) event_post((event_t){.type = EVENT_WLAN_UP});
    if (base == ETH_EVENT && id == ETHERNET_EVENT_DISCONNECTED) event_post((event_t){.type = EVENT_WLAN_DOWN});
}

void wlan_start(void) {
    ESP_ERROR_CHECK(esp_netif_init());
    ESP_ERROR_CHECK(esp_event_loop_create_default());
    esp_netif_config_t config = ESP_NETIF_DEFAULT_ETH();
    esp_netif_t *netif = esp_netif_new(&config);
    eth_mac_config_t mac = ETH_MAC_DEFAULT_CONFIG();
    eth_phy_config_t phy = ETH_PHY_DEFAULT_CONFIG();
    phy.autonego_timeout_ms = 100;
    esp_eth_config_t ethernet = ETH_DEFAULT_CONFIG(esp_eth_mac_new_openeth(&mac), esp_eth_phy_new_generic(&phy));
    esp_eth_handle_t handle;
    ESP_ERROR_CHECK(esp_eth_driver_install(&ethernet, &handle));
    ESP_ERROR_CHECK(esp_netif_attach(netif, esp_eth_new_netif_glue(handle)));
    ESP_ERROR_CHECK(esp_event_handler_register(ETH_EVENT, ESP_EVENT_ANY_ID, on_event, NULL));
    ESP_ERROR_CHECK(esp_event_handler_register(IP_EVENT, IP_EVENT_ETH_GOT_IP, on_event, NULL));
    ESP_ERROR_CHECK(esp_eth_start(handle));
}

bool wlan_set(const char *name, const char *password) {
    (void)name, (void)password;
    return true;  // the cable is in
}

int wlan_signal(void) {
    return -50;
}
