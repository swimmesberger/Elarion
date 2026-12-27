// Whether a release may be installed. The server is not asked: only the public keys built into the firmware count.
#pragma once

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

#define RELEASE_VERSION_SIZE 193  // 64 characters of up to three bytes and the end

typedef struct {
    char version[RELEASE_VERSION_SIZE];
    int64_t number;
    uint32_t size;
    uint8_t sha256[32];
} release_t;

// Checks a manifest as it came and its signature, base64 of DER. Returns NULL and the release, or why it is not installed.
const char *release_check(const char *manifest, const char *signature, const char *const *public_keys, const char *kind,
                          const char *hardware_model, int64_t running_number, release_t *release);
