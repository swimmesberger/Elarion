// How a device becomes one: a code that a person types, and a token that the device makes itself.
#pragma once

#include <stddef.h>
#include <stdint.h>

#include "device.h"

typedef enum {
    PAIRED,
    PAIRING_REFUSED,  // by the server; its reason is in the answer
    PAIRING_LATER,    // no answer that says anything: send the same request again, with the same token
} pairing_end_t;

// 32 random bytes as base64url without padding. Store it before the request is sent.
void pairing_token(const uint8_t random[32], char token[DEVICE_TOKEN_SIZE]);
// The body of the POST, which the caller frees.
char *pairing_request(const char *code, const char *token, const char *hardware_id);
// Reads its answer: the id of the device, or the code of the error.
pairing_end_t pairing_answer(const char *text, size_t length, char id[DEVICE_ID_SIZE], char *error, size_t error_size);
