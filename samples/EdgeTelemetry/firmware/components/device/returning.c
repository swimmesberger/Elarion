#include "returning.h"

#define FIRST_SECONDS 5
#define LONGEST_SECONDS 300

returning_t returning_after_status(int status) {
    if (status == 401) return RETURN_PAIRED;
    if (status == 403) return RETURN_LATER;
    return RETURN_SOON;
}

returning_t returning_after_close(int status) {
    // 1008 means blocked, retired or paired again: the status of the next upgrade says which.
    return status == 4001 ? RETURN_NEVER : RETURN_SOON;
}

uint32_t returning_seconds(uint32_t failures, uint32_t reconnect_seconds, uint32_t random) {
    // All devices lose their link when the server restarts: each returns at a random moment of its own.
    if (failures == 0) return random % (reconnect_seconds + 1);
    uint32_t longest = FIRST_SECONDS;
    for (uint32_t i = 1; i < failures && longest < LONGEST_SECONDS; i++) longest *= 2;
    if (longest > LONGEST_SECONDS) longest = LONGEST_SECONDS;
    return longest / 2 + random % (longest / 2 + 1);
}
