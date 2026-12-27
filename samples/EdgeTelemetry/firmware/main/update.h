// New firmware. The release passed the checks of components/device/release.c before it comes here.
#pragma once

#include <stdbool.h>

#include "device.h"

// Downloads the image into the place that does not run and checks it, on a task of its own. Posts EVENT_UPDATE_READY,
// EVENT_UPDATE_GONE or EVENT_UPDATE_FAILED. False when it could not begin.
bool update_begin(const char *server, const device_memory_t *memory, const char *id, const release_t *release);
// The next start is the new firmware.
bool update_use(void);

// Whether this firmware was just installed and runs on trial.
bool update_is_trial(void);
// It works: keep it.
void update_keep(void);
// It does not: start the old one.
void update_undo(void);
