#include "store.h"

#include <stdlib.h>
#include <string.h>

#include "nvs_flash.h"

static nvs_handle_t store;

void store_open(void) {
    // The usual answer to an error here is to erase the flash. This device would lose its credential with it, so it stops
    // instead; after an update that brings the old firmware back, which can read what is there.
    ESP_ERROR_CHECK(nvs_flash_init());
    ESP_ERROR_CHECK(nvs_open("sensor", NVS_READWRITE, &store));
}

// Reads what another version of the firmware may have written: fields it did not know are zero, others are left out.
// So the structures here grow at their end only.
static bool read(const char *key, void *value, size_t size) {
    memset(value, 0, size);
    size_t stored = 0;
    if (nvs_get_blob(store, key, NULL, &stored) != ESP_OK) return false;
    void *all = malloc(stored);
    bool is_read = all != NULL && nvs_get_blob(store, key, all, &stored) == ESP_OK;
    if (is_read) memcpy(value, all, stored < size ? stored : size);
    free(all);
    return is_read;
}

static bool write(const char *key, const void *value, size_t size) {
    return nvs_set_blob(store, key, value, size) == ESP_OK && nvs_commit(store) == ESP_OK;
}

void store_read_memory(device_memory_t *memory) {
    read("device", memory, sizeof *memory);
}

bool store_write_memory(const device_memory_t *memory) {
    return write("device", memory, sizeof *memory);
}

int store_read_interval(void) {
    int seconds;
    return read("interval", &seconds, sizeof seconds) ? seconds : 60;
}

bool store_write_interval(int seconds) {
    return write("interval", &seconds, sizeof seconds);
}

bool store_read_server(char server[STORE_SERVER_SIZE]) {
    return read("server", server, STORE_SERVER_SIZE);
}

bool store_write_server(const char *server) {
    char value[STORE_SERVER_SIZE] = {0};
    return strlcpy(value, server, sizeof value) < sizeof value && write("server", value, sizeof value);
}

bool store_read_pairing(store_pairing_t *pairing) {
    return read("pairing", pairing, sizeof *pairing);
}

bool store_write_pairing(const store_pairing_t *pairing) {
    return write("pairing", pairing, sizeof *pairing);
}

void store_forget_pairing(const store_pairing_t *answered) {
    store_pairing_t pairing;
    if (!store_read_pairing(&pairing) || strcmp(pairing.token, answered->token) != 0) return;
    nvs_erase_key(store, "pairing");
    nvs_commit(store);
}
