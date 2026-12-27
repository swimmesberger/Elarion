// The device's side of the Elarion device protocol: what to say next, and what to do with what the server says.
//
// It has no socket, no clock and no flash. The caller hands over each text that arrives (device_received) and sends the
// text of device_next until there is none. That is the same for a WebSocket and for single POST requests, and it is why
// test/ can play the whole protocol without a chip. One task owns a device_t; nothing here is safe to call from two.
//
// The protocol: https://elarion.wimmesberger.dev/docs/reference/device-protocol
#pragma once

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

#include "cJSON.h"
#include "release.h"

#define DEVICE_ID_SIZE 129    // 128 characters and the end
#define DEVICE_TOKEN_SIZE 44  // 43 characters and the end
#define DEVICE_UUID_SIZE 37
#define DEVICE_RESULT_SIZE 256
#define DEVICE_ERROR_SIZE 160  // the protocol allows 500 characters

typedef enum { COMMAND_NONE, COMMAND_RUNNING, COMMAND_SUCCEEDED, COMMAND_FAILED } command_state_t;

// What has to survive a restart. The caller stores it as it is.
typedef struct {
    char id[DEVICE_ID_SIZE];  // empty: not paired
    char token[DEVICE_TOKEN_SIZE];
    int64_t configuration;  // the version that is applied, or 0
    char command[DEVICE_UUID_SIZE];
    command_state_t command_state;
    char command_result[DEVICE_RESULT_SIZE];  // JSON, or empty
    char command_error[DEVICE_ERROR_SIZE];
    char update[DEVICE_UUID_SIZE];  // the release that was installed and started last
} device_memory_t;

// What the firmware is; built in, except for the reason of the restart.
typedef struct {
    const char *kind;
    const char *software_version;
    int64_t software_number;  // a release must have a higher one
    const char *hardware_model;
    const char *restart_reason;
    const char *const *public_keys;  // of releases, PEM, ends with NULL
} device_facts_t;

// How a command ended, or that it did not yet: then device_command_ended follows.
typedef struct {
    command_state_t state;
    const char *error;  // when it failed
    cJSON *result;      // when it succeeded and has one; device.c deletes it
} command_outcome_t;

// The answer to a question of the server, for which somebody waits. The firmware answers each name it does not know with
// is_unknown, so that nobody waits for nothing.
typedef struct {
    bool is_unknown;
    const char *error;  // why it cannot answer, or NULL
    cJSON *result;      // or NULL when there is nothing to say; device.c deletes it
} device_answer_t;

// How a call of the device's own ended.
typedef enum {
    CALL_DONE,
    CALL_REFUSED,  // the same call would be refused again
    CALL_LATER,    // nobody knows whether it was executed; call again
} call_end_t;

typedef struct {
    void *context;
    // Stores the memory. When it cannot, a command is not run: it could run twice.
    bool (*remember)(void *context, const device_memory_t *memory);
    // The server answered a hello or a report. The time is in Unix milliseconds.
    void (*heard)(void *context, int64_t time);
    // Applies and stores a configuration. Returns NULL, or why it cannot.
    const char *(*configure)(void *context, const cJSON *content);
    command_outcome_t (*run)(void *context, const char *name, const cJSON *arguments);
    // Answers at once: the task of the device does nothing else meanwhile.
    device_answer_t (*answer)(void *context, const char *name, const cJSON *arguments);
    // Installs a release that passed the checks, and calls device_update_starts,
    // device_update_failed or device_update_gone.
    void (*update)(void *context, const char *id, const release_t *release);
    void (*called)(void *context, call_end_t end, const cJSON *result);
} device_actions_t;

typedef struct {
    device_memory_t memory;
    int report_seconds;     // report at least this often
    int reconnect_seconds;  // after a lost link wait a random time up to this long

    // The rest belongs to device.c.
    device_facts_t facts;
    device_actions_t actions;
    bool connected;
    bool greeted;          // a hello was answered on this link
    int64_t last_id;       // of the messages this device sent
    int64_t awaited;       // the message that waits for its answer, or 0
    int sending;           // what that message is
    unsigned to_say;       // the parts of the next report
    unsigned said;         // the parts of the message that waits for its answer
    cJSON *status;
    cJSON *entries;        // things that happened, not sent yet
    cJSON *entries_said;   // sent, and not answered yet
    int64_t refused_configuration;
    char configuration_error[DEVICE_ERROR_SIZE];
    bool running;  // a command, right now
    char offered[DEVICE_UUID_SIZE];  // the release that is being installed or was refused
    bool updating;
    char update_error[DEVICE_ERROR_SIZE];
    char *answer;  // to a question of the server, not sent yet
    char call_method[64];
    cJSON *call_params;
} device_t;

void device_init(device_t *device, const device_facts_t *facts, const device_actions_t *actions, const device_memory_t *memory);
// Forgets everything that was to be said, for example after pairing again.
void device_free(device_t *device);

// A link was opened, or a round of POST requests begins.
void device_connected(device_t *device);
// It ended. What was not answered is said again on the next one.
void device_disconnected(device_t *device);

// The next message, which the caller sends and frees, or NULL when there is nothing to say. While an answer is awaited that is
// only the answer to a question of the server.
char *device_next(device_t *device, int64_t uptime_seconds);
// A message of the server. False when this link is of no use any more: close it and return later.
bool device_received(device_t *device, const char *text, size_t length);

// The whole status, which replaces the last one. Takes over the object.
void device_set_status(device_t *device, cJSON *status);
// Something that happened, for the device's history: kind, message, data, at, key. Takes over the object.
void device_add_entry(device_t *device, cJSON *entry);
// Calls an operation of the application. Takes over the parameters. False, and nothing is taken, while another call is open.
bool device_call(device_t *device, const char *method, cJSON *params);

// Whether a call is open, and whether a message waits for its answer.
bool device_calls(const device_t *device);
bool device_waits(const device_t *device);

void device_command_ended(device_t *device, command_outcome_t outcome);
// The new firmware is installed; the caller restarts next.
void device_update_starts(device_t *device);
void device_update_failed(device_t *device, const char *error);
// The server does not offer the release any longer. That is no failure; a later offer is looked at afresh.
void device_update_gone(device_t *device);
