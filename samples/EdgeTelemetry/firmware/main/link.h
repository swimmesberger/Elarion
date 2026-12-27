// The way to the server: a WebSocket, and a single POST for pairing.
#pragma once

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

#include "device.h"

// "Bearer {id}.{token}"
#define LINK_BEARER_SIZE (8 + DEVICE_ID_SIZE + DEVICE_TOKEN_SIZE)
void link_bearer(const device_memory_t *memory, char bearer[LINK_BEARER_SIZE]);

// Opens a link. What becomes of it arrives as events that carry this number. Returns false when it could not begin.
bool link_open(uint32_t number, const char *server, const device_memory_t *memory);
void link_close(void);
bool link_send(const char *text);

// Sends one message without a credential and returns the answer, which the caller frees, or NULL when there was none.
char *link_post(const char *server, const char *text, size_t *length);
