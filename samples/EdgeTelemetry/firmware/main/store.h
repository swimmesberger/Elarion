// What survives a restart, in the flash (NVS).
#pragma once

#include <stdbool.h>

#include "device.h"

#define STORE_SERVER_SIZE 200
#define STORE_CODE_SIZE 32

// A pairing that was begun. It is kept until the server answered it, with the token that was sent.
typedef struct {
    char code[STORE_CODE_SIZE];
    char token[DEVICE_TOKEN_SIZE];
} store_pairing_t;

void store_open(void);

void store_read_memory(device_memory_t *memory);
bool store_write_memory(const device_memory_t *memory);

// The seconds between two measurements, from the configuration the device last took.
int store_read_interval(void);
bool store_write_interval(int seconds);

bool store_read_server(char server[STORE_SERVER_SIZE]);
bool store_write_server(const char *server);

bool store_read_pairing(store_pairing_t *pairing);
bool store_write_pairing(const store_pairing_t *pairing);
// Forgets this pairing, unless somebody typed another code meanwhile.
void store_forget_pairing(const store_pairing_t *answered);
