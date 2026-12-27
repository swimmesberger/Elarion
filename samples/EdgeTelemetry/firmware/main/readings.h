// What was measured and is not with the server yet. It has no ESP-IDF, so test/ tries it out.
#pragma once

#include <stdint.h>

#include "cJSON.h"

#define READINGS_KEPT 256     // the oldest is given up for a new one
#define READINGS_AT_ONCE 24   // in one call

// Notes a value at an uptime in milliseconds. The metric is a constant.
void readings_add(const char *metric, double value, int64_t uptime);
// The device has no clock of its own: the server says the time with each answer.
void readings_set_time(int64_t unix_milliseconds, int64_t uptime);
// The parameters of telemetry.ingest with the oldest readings, or NULL when there are none or the time is not known yet.
cJSON *readings_next(void);
// The server has those of the last readings_next, or will never take them.
void readings_done(void);
// The message was too large for the server: half as many go into the next one.
void readings_less(void);
