#include "pairing.h"

#include <string.h>

void pairing_token(const uint8_t random[32], char token[DEVICE_TOKEN_SIZE]) {
    static const char digits[] = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
    size_t length = 0;
    uint32_t bits = 0;
    int count = 0;
    for (size_t i = 0; i < 32; i++) {
        bits = bits << 8 | random[i];
        for (count += 8; count >= 6; count -= 6) token[length++] = digits[bits >> (count - 6) & 63];
    }
    token[length++] = digits[bits << (6 - count) & 63];
    token[length] = 0;
}

char *pairing_request(const char *code, const char *token, const char *hardware_id) {
    cJSON *message = cJSON_CreateObject();
    cJSON_AddStringToObject(message, "jsonrpc", "2.0");
    cJSON_AddNumberToObject(message, "id", 1);
    cJSON_AddStringToObject(message, "method", "devices.pair");
    cJSON *params = cJSON_AddObjectToObject(message, "params");
    cJSON_AddStringToObject(params, "code", code);
    cJSON_AddStringToObject(params, "token", token);
    if (hardware_id != NULL) cJSON_AddStringToObject(params, "hardwareId", hardware_id);
    char *text = cJSON_PrintUnformatted(message);
    cJSON_Delete(message);
    return text;
}

pairing_end_t pairing_answer(const char *text, size_t length, char id[DEVICE_ID_SIZE], char *error, size_t error_size) {
    pairing_end_t end = PAIRING_LATER;
    cJSON *message = cJSON_ParseWithLength(text, length);
    const cJSON *device = cJSON_GetObjectItemCaseSensitive(cJSON_GetObjectItemCaseSensitive(message, "result"), "deviceId");
    const cJSON *refusal = cJSON_GetObjectItemCaseSensitive(message, "error");
    const cJSON *code = cJSON_GetObjectItemCaseSensitive(cJSON_GetObjectItemCaseSensitive(refusal, "data"), "code");
    if (cJSON_IsString(device) && strlen(device->valuestring) < DEVICE_ID_SIZE && device->valuestring[0] != 0) {
        strcpy(id, device->valuestring);
        end = PAIRED;
    }
    // -32603 is a fault of the server: it may have paired the device all the same.
    else if (cJSON_IsString(code) && cJSON_GetNumberValue(cJSON_GetObjectItemCaseSensitive(refusal, "code")) != -32603) {
        strlcpy(error, code->valuestring, error_size);
        end = PAIRING_REFUSED;
    }
    cJSON_Delete(message);
    return end;
}
