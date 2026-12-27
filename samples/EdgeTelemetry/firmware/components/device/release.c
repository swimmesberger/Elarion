#include "release.h"

#include <string.h>

#include "cJSON.h"
#include "mbedtls/base64.h"
#include "mbedtls/pk.h"
#include "psa/crypto.h"

#define FORMAT "elarion.device.release.v1"
#define MANIFEST_MAX 4096
#define TEXT_MAX 64
#define SIGNATURE_MAX 80

// The signature is over the text as it came, so it is checked before anything reads the text as JSON.
static bool is_signed(const char *manifest, const char *signature, const char *const *public_keys) {
    uint8_t der[SIGNATURE_MAX];
    size_t der_length = 0;
    if (mbedtls_base64_decode(der, sizeof der, &der_length, (const uint8_t *)signature, strlen(signature)) != 0) return false;

    uint8_t digest[32];
    size_t digest_length = 0;
    if (psa_crypto_init() != PSA_SUCCESS ||
        psa_hash_compute(PSA_ALG_SHA_256, (const uint8_t *)manifest, strlen(manifest), digest, sizeof digest, &digest_length) !=
            PSA_SUCCESS)
        return false;

    for (; *public_keys != NULL; public_keys++) {
        mbedtls_pk_context key;
        mbedtls_pk_init(&key);
        bool fits = mbedtls_pk_parse_public_key(&key, (const uint8_t *)*public_keys, strlen(*public_keys) + 1) == 0 &&
                    mbedtls_pk_verify(&key, MBEDTLS_MD_SHA256, digest, sizeof digest, der, der_length) == 0;
        mbedtls_pk_free(&key);
        if (fits) return true;
    }
    return false;
}

// Two members of one name could be read as one value here and as the other by the server.
static bool names_twice(const cJSON *item) {
    for (const cJSON *member = item->child; member != NULL; member = member->next) {
        if (cJSON_IsObject(item))
            for (const cJSON *other = member->next; other != NULL; other = other->next)
                if (strcmp(member->string, other->string) == 0) return true;
        if (names_twice(member)) return true;
    }
    return false;
}

// 1 to 64 characters without a control character, or NULL.
static const char *text_of(const cJSON *item) {
    if (!cJSON_IsString(item)) return NULL;
    size_t characters = 0;
    for (const uint8_t *at = (const uint8_t *)item->valuestring; *at != 0; at++) {
        if (*at < 0x20 || *at == 0x7f || (at[0] == 0xc2 && at[1] >= 0x80 && at[1] < 0xa0)) return NULL;
        if ((*at & 0xc0) != 0x80) characters++;
    }
    return characters > 0 && characters <= TEXT_MAX ? item->valuestring : NULL;
}

static bool whole_number(const cJSON *item, int64_t *number) {
    if (!cJSON_IsNumber(item) || item->valuedouble < 1 || item->valuedouble > INT32_MAX) return false;
    *number = (int64_t)item->valuedouble;
    return (double)*number == item->valuedouble;
}

static bool digest_of(const cJSON *item, uint8_t digest[32]) {
    if (!cJSON_IsString(item) || strlen(item->valuestring) != 64) return false;
    for (size_t i = 0; i < 64; i++) {
        char c = item->valuestring[i];
        int digit = c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : -1;
        if (digit < 0) return false;
        digest[i / 2] = (uint8_t)(digest[i / 2] << 4 | digit);
    }
    return true;
}

// No models, or none named, is a release for every hardware model.
static bool fits_hardware(const cJSON *models, const char *hardware_model, bool *is_valid) {
    *is_valid = models == NULL || cJSON_IsArray(models);
    if (!*is_valid || cJSON_GetArraySize(models) == 0) return *is_valid;
    bool fits = false;
    const cJSON *model;
    cJSON_ArrayForEach(model, models) {
        const char *name = text_of(model);
        if (name == NULL) return *is_valid = false;
        fits |= strcmp(name, hardware_model) == 0;
    }
    return fits;
}

static const char *check(const cJSON *manifest, const char *kind, const char *hardware_model, int64_t running_number,
                         release_t *release) {
    static const char invalid[] = "The manifest is not valid.";
    if (!cJSON_IsObject(manifest) || names_twice(manifest)) return invalid;
    const char *format = text_of(cJSON_GetObjectItemCaseSensitive(manifest, "format"));
    if (format == NULL || strcmp(format, FORMAT) != 0) return "The format of the manifest is not known.";
    const char *for_kind = text_of(cJSON_GetObjectItemCaseSensitive(manifest, "kind"));
    const char *version = text_of(cJSON_GetObjectItemCaseSensitive(manifest, "version"));
    int64_t size = 0;
    bool has_models = false;
    bool fits = fits_hardware(cJSON_GetObjectItemCaseSensitive(manifest, "models"), hardware_model, &has_models);
    if (for_kind == NULL || version == NULL || !has_models ||
        !whole_number(cJSON_GetObjectItemCaseSensitive(manifest, "number"), &release->number) ||
        !whole_number(cJSON_GetObjectItemCaseSensitive(manifest, "size"), &size) ||
        !digest_of(cJSON_GetObjectItemCaseSensitive(manifest, "sha256"), release->sha256) ||
        strlcpy(release->version, version, sizeof release->version) >= sizeof release->version)
        return invalid;
    release->size = (uint32_t)size;
    if (strcmp(for_kind, kind) != 0) return "The release is for another kind of device.";
    if (!fits) return "The release is for other hardware.";
    // An older release is signed as well as a new one: this keeps an old fault from being brought back.
    if (release->number <= running_number) return "The release is not newer than the software that runs.";
    return NULL;
}

const char *release_check(const char *manifest, const char *signature, const char *const *public_keys, const char *kind,
                          const char *hardware_model, int64_t running_number, release_t *release) {
    memset(release, 0, sizeof *release);
    if (strlen(manifest) > MANIFEST_MAX) return "The manifest is too long.";
    if (!is_signed(manifest, signature, public_keys)) return "The signature fits none of the keys of this device.";
    cJSON *json = cJSON_ParseWithOpts(manifest, NULL, true);
    const char *problem = check(json, kind, hardware_model, running_number, release);
    cJSON_Delete(json);
    return problem;
}
