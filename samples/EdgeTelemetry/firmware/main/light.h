#pragma once

#include <stdbool.h>

void light_init(void);
// Blinks for so many seconds, then posts EVENT_LIGHT_DONE. False when it cannot.
bool light_blink(int seconds);
