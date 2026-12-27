#pragma once

#include <stdbool.h>

// Joins the network that was set before, if any, and joins again when it is lost. Posts EVENT_WLAN_UP and EVENT_WLAN_DOWN.
void wlan_start(void);
// The Wi-Fi driver keeps both in the flash.
bool wlan_set(const char *name, const char *password);
// In dBm, or 0 without a network.
int wlan_signal(void);
