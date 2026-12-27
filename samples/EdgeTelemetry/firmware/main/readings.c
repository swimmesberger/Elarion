#include "readings.h"

#include <stdbool.h>
#include <stdio.h>
#include <time.h>

typedef struct {
    const char *metric;
    double value;
    int64_t at;
    bool is_time;  // at is Unix time; before the first answer of the server it is the uptime
} reading_t;

static reading_t kept[READINGS_KEPT];
static uint32_t first, next;  // they count on and on; the place is the remainder
static uint32_t sent;         // up to here the last readings_next went
static uint32_t at_once = READINGS_AT_ONCE;
static int64_t offset;        // from the uptime to Unix time, or 0

void readings_add(const char *metric, double value, int64_t uptime) {
    if (next - first == READINGS_KEPT) first++;
    kept[next++ % READINGS_KEPT] =
        (reading_t){.metric = metric, .value = value, .at = uptime + offset, .is_time = offset != 0};
}

void readings_set_time(int64_t unix_milliseconds, int64_t uptime) {
    if (unix_milliseconds <= 0) return;
    offset = unix_milliseconds - uptime;
    // Each reading gets its time once. The server knows a reading by it, so one that is sent again has to be the same.
    for (uint32_t i = first; i != next; i++) {
        reading_t *reading = &kept[i % READINGS_KEPT];
        if (!reading->is_time) reading->at += offset;
        reading->is_time = true;
    }
}

cJSON *readings_next(void) {
    if (first == next || offset == 0) return NULL;
    cJSON *params = cJSON_CreateObject();
    cJSON *readings = cJSON_AddArrayToObject(params, "readings");
    for (sent = first; sent != next && sent - first < at_once; sent++) {
        const reading_t *reading = &kept[sent % READINGS_KEPT];
        time_t seconds = (time_t)(reading->at / 1000);
        struct tm parts;
        char at[40];
        size_t length = strftime(at, sizeof at, "%Y-%m-%dT%H:%M:%S", gmtime_r(&seconds, &parts));
        snprintf(at + length, sizeof at - length, ".%03dZ", (int)(reading->at % 1000));
        cJSON *item = cJSON_CreateObject();
        cJSON_AddStringToObject(item, "metric", reading->metric);
        cJSON_AddNumberToObject(item, "value", reading->value);
        cJSON_AddStringToObject(item, "recordedAt", at);
        cJSON_AddItemToArray(readings, item);
    }
    return params;
}

void readings_done(void) {
    // While they were on their way, new ones may have pushed some of them out already.
    if ((int32_t)(sent - first) > 0) first = sent;
}

void readings_less(void) {
    if (at_once > 1) at_once /= 2;
}
