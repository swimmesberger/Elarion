#include "console.h"

#include <stdio.h>
#include <string.h>

#include "esp_console.h"
#include "esp_random.h"
#include "esp_system.h"
#include "events.h"
#include "pairing.h"
#include "store.h"
#include "wlan.h"

static int wlan(int count, char **values) {
    if (count < 2 || count > 3 || !wlan_set(values[1], count == 3 ? values[2] : "")) {
        printf("wlan <name> [password], with quotes around a name with spaces\n");
        return 1;
    }
    return 0;
}

static int server(int count, char **values) {
    bool is_safe = count == 2 && strncmp(values[1], "https://", 8) == 0;
#if CONFIG_SENSOR_PLAIN_HTTP
    is_safe |= count == 2 && strncmp(values[1], "http://", 7) == 0;
#endif
    if (!is_safe || !store_write_server(values[1])) {
        printf("server https://<host>/device\n");
        return 1;
    }
    event_post((event_t){.type = EVENT_SETTINGS});
    return 0;
}

static int pair(int count, char **values) {
    store_pairing_t pairing = {0}, known;
    if (count != 2 || strlcpy(pairing.code, values[1], sizeof pairing.code) >= sizeof pairing.code) {
        printf("pair <code>, which an operator gets for a new device\n");
        return 1;
    }
    // The device makes its token itself and stores it before it says it: when the answer is lost, it asks again with the
    // same one, also when somebody types the same code again. The radio is on, so these are true random bytes.
    if (!store_read_pairing(&known) || strcmp(known.code, pairing.code) != 0) {
        uint8_t random[32];
        esp_fill_random(random, sizeof random);
        pairing_token(random, pairing.token);
        if (!store_write_pairing(&pairing)) {
            printf("The flash cannot be written.\n");
            return 1;
        }
    }
    event_post((event_t){.type = EVENT_SETTINGS});
    return 0;
}

static int show(int count, char **values) {
    (void)count, (void)values;
    char address[STORE_SERVER_SIZE];
    device_memory_t memory;
    store_read_memory(&memory);
    printf("server  %s\ndevice  %s\nsignal  %d dBm\n", store_read_server(address) ? address : "not set",
           memory.id[0] != 0 ? memory.id : "not paired", wlan_signal());
    return 0;
}

static int restart(int count, char **values) {
    (void)count, (void)values;
    esp_restart();
}

void console_start(void) {
    static const esp_console_cmd_t commands[] = {
        {.command = "wlan", .help = "Joins a network: wlan <name> [password]", .func = wlan},
        {.command = "server", .help = "Sets the server: server https://<host>/device", .func = server},
        {.command = "pair", .help = "Pairs this device: pair <code>", .func = pair},
        {.command = "show", .help = "Shows what is set", .func = show},
        {.command = "restart", .help = "Restarts", .func = restart},
    };
    esp_console_repl_t *repl;
    esp_console_repl_config_t config = ESP_CONSOLE_REPL_CONFIG_DEFAULT();
    config.prompt = "sensor>";
    esp_console_dev_uart_config_t uart = ESP_CONSOLE_DEV_UART_CONFIG_DEFAULT();
    ESP_ERROR_CHECK(esp_console_new_repl_uart(&uart, &config, &repl));
    for (size_t i = 0; i < sizeof commands / sizeof *commands; i++) ESP_ERROR_CHECK(esp_console_cmd_register(&commands[i]));
    ESP_ERROR_CHECK(esp_console_start_repl(repl));
}
