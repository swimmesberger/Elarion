// Everything that happens reaches one queue, and one task (main.c) acts on it. No other task touches the device.
#pragma once

#include <stdint.h>

typedef enum {
    EVENT_WLAN_UP,
    EVENT_WLAN_DOWN,
    EVENT_SETTINGS,     // somebody changed something on the console
    EVENT_LINK_OPEN,
    EVENT_LINK_TEXT,    // text, of value bytes; whoever takes the event frees it
    EVENT_LINK_ENDED,   // value: the status of the refused upgrade, or 0; close_status
    EVENT_LIGHT_DONE,
    EVENT_UPDATE_READY,
    EVENT_UPDATE_GONE,    // the server does not offer the release any longer
    EVENT_UPDATE_FAILED,  // reason, a constant
} event_type_t;

typedef struct {
    event_type_t type;
    uint32_t link;  // which one, since what an old link said can still be in the queue
    int value;
    int close_status;
    char *text;
    const char *reason;
} event_t;

void event_post(event_t event);
