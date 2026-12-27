// When a device tries again: a link that ended, a pairing or a call that got no answer it can use.
// Times are milliseconds of the device's uptime.
#pragma once

#include <stdbool.h>
#include <stdint.h>

typedef enum {
    RETURN_SOON,    // after a random time that grows
    RETURN_BUSY,    // the same, and not within 30 seconds: the server cannot serve this device now
    RETURN_LATER,   // blocked: after an hour, or when somebody restarts the device
    RETURN_NEVER,   // another device has this credential: only when somebody restarts this one
    RETURN_PAIRED,  // the credential is gone: only with a new pairing code
} returning_t;

typedef struct {
    returning_t why;
    uint32_t failures;  // since the last success
    int64_t at;
} returns_t;  // all zero is: at once

// What the HTTP status of a refused upgrade means; 0 when there was none.
returning_t returning_after_status(int status);
// What the close status of a link that was open means; 0 when there was none.
returning_t returning_after_close(int status);

// A link ended. was_greeted is whether the server had answered its hello: a link that only opened is a failure too.
void returns_after(returns_t *returns, returning_t why, bool was_greeted, uint32_t reconnect_seconds, int64_t now, uint32_t random);
// Something failed that is worth another try.
void returns_again(returns_t *returns, int64_t now, uint32_t random);
// The network is back, for all devices of a site at once: each waits up to spread_seconds, and never less than it had to.
void returns_with_network(returns_t *returns, uint32_t spread_seconds, int64_t now, uint32_t random);
bool returns_now(const returns_t *returns, int64_t now);
