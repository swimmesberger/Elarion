#include "returning.h"

#define FIRST 5
#define LONGEST 300
#define BUSY 30
#define BLOCKED (60 * 60)

returning_t returning_after_status(int status) {
    if (status == 401) return RETURN_PAIRED;
    if (status == 403) return RETURN_LATER;
    // The WebSocket client does not show the Retry-After header, which says 30 seconds.
    return status == 503 ? RETURN_BUSY : RETURN_SOON;
}

returning_t returning_after_close(int status) {
    // 1008 means blocked, retired or paired again: the status of the next upgrade says which.
    return status == 4001 ? RETURN_NEVER : RETURN_SOON;
}

static uint32_t growing(uint32_t failures, uint32_t random) {
    uint32_t longest = FIRST;
    for (uint32_t i = 1; i < failures && longest < LONGEST; i++) longest *= 2;
    if (longest > LONGEST) longest = LONGEST;
    return longest / 2 + random % (longest / 2 + 1);
}

void returns_after(returns_t *returns, returning_t why, bool was_greeted, uint32_t reconnect_seconds, int64_t now, uint32_t random) {
    returns->why = why;
    returns->failures = was_greeted ? 0 : returns->failures + 1;
    // All devices lose their link when the server restarts: each returns at a random moment of its own.
    uint32_t seconds = was_greeted ? random % (reconnect_seconds + 1) : growing(returns->failures, random);
    if (why == RETURN_BUSY && seconds < BUSY) seconds = BUSY + random % BUSY;
    if (why == RETURN_LATER) seconds = BLOCKED;
    returns->at = why == RETURN_NEVER || why == RETURN_PAIRED ? INT64_MAX : now + seconds * 1000LL;
}

void returns_again(returns_t *returns, int64_t now, uint32_t random) {
    returns_after(returns, RETURN_SOON, false, 0, now, random);
}

void returns_with_network(returns_t *returns, uint32_t spread_seconds, int64_t now, uint32_t random) {
    int64_t at = now + random % (spread_seconds + 1) * 1000LL;
    if (at > returns->at) returns->at = at;
}

bool returns_now(const returns_t *returns, int64_t now) {
    return now >= returns->at;
}
