// When a device returns after its link ended, and when it does not.
#pragma once

#include <stdint.h>

typedef enum {
    RETURN_SOON,    // after returning_seconds
    RETURN_LATER,   // blocked: after hours, or when somebody restarts the device
    RETURN_NEVER,   // another device has this credential: only when somebody restarts this one
    RETURN_PAIRED,  // the credential is gone: only with a new pairing code
} returning_t;

// What the HTTP status of a refused upgrade means; 0 when there was none.
returning_t returning_after_status(int status);
// What the close status of a link that was open means; 0 when there was none.
returning_t returning_after_close(int status);
// Seconds to wait. failures counts the attempts that failed since the last link; 0 is a link that was lost.
uint32_t returning_seconds(uint32_t failures, uint32_t reconnect_seconds, uint32_t random);
