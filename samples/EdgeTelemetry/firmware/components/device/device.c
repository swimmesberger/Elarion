#include "device.h"

#include <stdlib.h>
#include <string.h>

// The parts of a report. What has to be said is a bit in to_say, moves to said with the message, and comes back when no
// answer comes, so nothing is lost with a link and nothing is said twice without a reason.
enum { STATUS = 1, ENTRIES = 2, CONFIGURATION = 4, COMMAND = 8, UPDATE = 16 };
// What waits for its answer.
enum { NOTHING, HELLO, REPORT, CALL };

static const cJSON *member(const cJSON *object, const char *name) {
    return cJSON_GetObjectItemCaseSensitive(object, name);
}

static const char *text_of(const cJSON *object, const char *name) {
    return cJSON_GetStringValue(member(object, name));
}

static int64_t number_of(const cJSON *object, const char *name, int64_t otherwise) {
    const cJSON *item = member(object, name);
    return cJSON_IsNumber(item) ? (int64_t)item->valuedouble : otherwise;
}

static bool remember(device_t *device) {
    return device->actions.remember(device->actions.context, &device->memory);
}

void device_init(device_t *device, const device_facts_t *facts, const device_actions_t *actions, const device_memory_t *memory) {
    memset(device, 0, sizeof *device);
    device->facts = *facts;
    device->actions = *actions;
    device->memory = *memory;
    device->report_seconds = 60;
    device->reconnect_seconds = 30;
    // The device restarted in the middle of a command, and nobody knows what became of it.
    if (device->memory.command_state == COMMAND_RUNNING)
        device_command_ended(device, (command_outcome_t){.state = COMMAND_FAILED, .error = "The device restarted."});
}

void device_free(device_t *device) {
    cJSON_Delete(device->status);
    cJSON_Delete(device->entries);
    cJSON_Delete(device->entries_said);
    cJSON_Delete(device->call_params);
    free(device->answer);
    memset(device, 0, sizeof *device);
}

void device_connected(device_t *device) {
    device_disconnected(device);
    device->connected = true;
}

// What the message in flight held was not taken: it is said again, before what came later.
static void say_again(device_t *device) {
    device->to_say |= device->said;
    device->said = 0;
    if (device->entries_said != NULL) {
        cJSON *entry;
        while ((entry = cJSON_DetachItemFromArray(device->entries, 0)) != NULL) cJSON_AddItemToArray(device->entries_said, entry);
        cJSON_Delete(device->entries);
        device->entries = device->entries_said;
        device->entries_said = NULL;
    }
}

static void end_call(device_t *device, call_end_t end, const cJSON *result) {
    cJSON_Delete(device->call_params);
    device->call_params = NULL;
    device->actions.called(device->actions.context, end, result);
}

void device_disconnected(device_t *device) {
    int sending = device->sending;
    device->connected = device->greeted = false;
    device->awaited = 0;
    device->sending = NOTHING;
    free(device->answer);  // whoever asked knows that the link is gone
    device->answer = NULL;
    say_again(device);
    if (sending == CALL) end_call(device, CALL_LATER, NULL);
}

// ---------------------------------------------------------------------------------------------------------------------------
// What the device says

static void add_configuration(device_t *device, cJSON *params) {
    bool refused = device->said & CONFIGURATION && device->refused_configuration != 0;
    int64_t version = refused ? device->refused_configuration : device->memory.configuration;
    if (version == 0) return;
    cJSON *configuration = cJSON_AddObjectToObject(params, "configuration");
    cJSON_AddNumberToObject(configuration, "version", (double)version);
    if (refused) cJSON_AddStringToObject(configuration, "error", device->configuration_error);
}

static void add_command(const device_memory_t *memory, cJSON *params) {
    static const char *const states[] = {"", "running", "succeeded", "failed"};
    cJSON *command = cJSON_AddObjectToObject(params, "command");
    cJSON_AddStringToObject(command, "id", memory->command);
    cJSON_AddStringToObject(command, "state", states[memory->command_state]);
    if (memory->command_state == COMMAND_FAILED) cJSON_AddStringToObject(command, "error", memory->command_error);
    if (memory->command_state == COMMAND_SUCCEEDED && memory->command_result[0] != 0)
        cJSON_AddRawToObject(command, "result", memory->command_result);
}

// Everything that is to be said, for a hello or a report.
static void add_report(device_t *device, cJSON *params, bool is_hello) {
    device->said = device->to_say;
    device->to_say = 0;
    if (is_hello || device->said & CONFIGURATION) add_configuration(device, params);
    if (device->said & COMMAND) add_command(&device->memory, params);
    if (device->said & STATUS) cJSON_AddItemToObject(params, "status", cJSON_Duplicate(device->status, true));
    if (device->said & ENTRIES) {
        cJSON_AddItemToObject(params, "entries", cJSON_Duplicate(device->entries, true));
        device->entries_said = device->entries;
        device->entries = NULL;
    }
    if (device->said & UPDATE) {
        cJSON *update = cJSON_AddObjectToObject(params, "update");
        cJSON_AddStringToObject(update, "id", device->offered);
        cJSON_AddStringToObject(update, "error", device->update_error);
    }
}

static void add_facts(const device_facts_t *facts, int64_t uptime_seconds, cJSON *params) {
    cJSON_AddStringToObject(params, "softwareVersion", facts->software_version);
    cJSON_AddStringToObject(params, "hardwareModel", facts->hardware_model);
    cJSON_AddNumberToObject(params, "uptimeSeconds", (double)uptime_seconds);
    cJSON_AddStringToObject(params, "restartReason", facts->restart_reason);
}

char *device_next(device_t *device, int64_t uptime_seconds) {
    if (device->answer != NULL) {
        char *answer = device->answer;
        device->answer = NULL;
        return answer;
    }
    if (!device->connected || device->awaited != 0) return NULL;
    if (device->greeted && device->to_say == 0 && device->call_params == NULL) return NULL;

    const char *method;
    cJSON *params;
    if (!device->greeted) {
        device->sending = HELLO;
        method = "devices.hello";
        params = cJSON_CreateObject();
        add_facts(&device->facts, uptime_seconds, params);
        add_report(device, params, true);
    }
    else if (device->to_say != 0) {
        device->sending = REPORT;
        method = "devices.report";
        params = cJSON_CreateObject();
        add_report(device, params, false);
    }
    else {
        device->sending = CALL;
        method = device->call_method;
        params = cJSON_Duplicate(device->call_params, true);
    }

    device->awaited = ++device->last_id;
    cJSON *message = cJSON_CreateObject();
    cJSON_AddStringToObject(message, "jsonrpc", "2.0");
    cJSON_AddNumberToObject(message, "id", (double)device->awaited);
    cJSON_AddStringToObject(message, "method", method);
    cJSON_AddItemToObject(message, "params", params);
    char *text = cJSON_PrintUnformatted(message);
    cJSON_Delete(message);
    return text;
}

void device_set_status(device_t *device, cJSON *status) {
    cJSON_Delete(device->status);
    device->status = status;
    device->to_say |= STATUS;
}

void device_add_entry(device_t *device, cJSON *entry) {
    if (device->entries == NULL) device->entries = cJSON_CreateArray();
    cJSON_AddItemToArray(device->entries, entry);
    device->to_say |= ENTRIES;
}

bool device_call(device_t *device, const char *method, cJSON *params) {
    if (device->call_params != NULL || strlcpy(device->call_method, method, sizeof device->call_method) >= sizeof device->call_method)
        return false;
    device->call_params = params;
    return true;
}

bool device_calls(const device_t *device) {
    return device->call_params != NULL;
}

bool device_waits(const device_t *device) {
    return device->awaited != 0;
}

// ---------------------------------------------------------------------------------------------------------------------------
// Configuration

static void configure(device_t *device, const cJSON *offer) {
    int64_t version = number_of(offer, "version", 0);
    if (version <= device->memory.configuration) return;
    const char *error = device->actions.configure(device->actions.context, member(offer, "content"));
    if (error == NULL) {
        // The content is stored by now. A device that loses its power in between gets this version once more.
        device->memory.configuration = version;
        device->refused_configuration = 0;
        remember(device);
    }
    else {
        device->refused_configuration = version;
        strlcpy(device->configuration_error, error, sizeof device->configuration_error);
    }
    device->to_say |= CONFIGURATION;
}

// ---------------------------------------------------------------------------------------------------------------------------
// Commands

void device_command_ended(device_t *device, command_outcome_t outcome) {
    device_memory_t *memory = &device->memory;
    memory->command_state = outcome.state;
    memory->command_result[0] = memory->command_error[0] = 0;
    if (outcome.state == COMMAND_FAILED)
        strlcpy(memory->command_error, outcome.error != NULL ? outcome.error : "It failed.", sizeof memory->command_error);
    // A result that does not fit is left out; the command succeeded all the same.
    if (outcome.result != NULL && !cJSON_PrintPreallocated(outcome.result, memory->command_result, sizeof memory->command_result, false))
        memory->command_result[0] = 0;
    cJSON_Delete(outcome.result);
    device->running = outcome.state == COMMAND_RUNNING;
    remember(device);  // before it is reported
    device->to_say |= COMMAND;
}

static void run(device_t *device, const cJSON *command) {
    const char *id = text_of(command, "id");
    const char *name = text_of(command, "name");
    if (id == NULL || name == NULL || strlen(id) >= DEVICE_UUID_SIZE) return;
    if (strcmp(id, device->memory.command) == 0) {
        device->to_say |= COMMAND;  // it arrived twice: the same answer, and it is not run again
        return;
    }
    if (device->running) return;  // there is one at a time; the server sends this one again

    // It arrived just now, so expiresInSeconds is not over. From here on the device knows that it began.
    strcpy(device->memory.command, id);
    device->memory.command_state = COMMAND_RUNNING;
    if (!remember(device)) {
        device_command_ended(device, (command_outcome_t){.state = COMMAND_FAILED, .error = "The command could not be stored."});
        return;
    }
    device_command_ended(device, device->actions.run(device->actions.context, name, member(command, "arguments")));
}

// ---------------------------------------------------------------------------------------------------------------------------
// Questions of the server

static void answer(device_t *device, const cJSON *id, const char *name, const cJSON *arguments) {
    device_answer_t given = device->actions.answer(device->actions.context, name, arguments);
    cJSON *message = cJSON_CreateObject();
    cJSON_AddStringToObject(message, "jsonrpc", "2.0");
    cJSON_AddItemToObject(message, "id", cJSON_Duplicate(id, true));
    if (given.is_unknown || given.error != NULL) {
        cJSON *error = cJSON_AddObjectToObject(message, "error");
        cJSON_AddNumberToObject(error, "code", given.is_unknown ? -32601 : -32000);
        cJSON_AddStringToObject(error, "message", given.error != NULL ? given.error : "The question is not known.");
        cJSON_Delete(given.result);
    }
    else cJSON_AddItemToObject(message, "result", given.result != NULL ? given.result : cJSON_CreateNull());
    // The server asks again only when it does not wait for the last answer any more.
    free(device->answer);
    device->answer = cJSON_PrintUnformatted(message);
    cJSON_Delete(message);
}

// ---------------------------------------------------------------------------------------------------------------------------
// New firmware

void device_update_failed(device_t *device, const char *error) {
    device->updating = false;
    strlcpy(device->update_error, error, sizeof device->update_error);
    device->to_say |= UPDATE;
}

void device_update_gone(device_t *device) {
    device->updating = false;
    device->offered[0] = 0;
}

void device_update_starts(device_t *device) {
    strcpy(device->memory.update, device->offered);
    remember(device);
}

static void update(device_t *device, const cJSON *offer) {
    const char *id = text_of(offer, "id");
    const char *manifest = text_of(offer, "manifest");
    const char *signature = text_of(offer, "signature");
    if (id == NULL || manifest == NULL || signature == NULL || strlen(id) >= DEVICE_UUID_SIZE) return;
    if (device->updating || strcmp(id, device->offered) == 0) return;  // the offer comes with every answer

    strcpy(device->offered, id);
    if (strcmp(id, device->memory.update) == 0) {
        device_update_failed(device, "The new firmware was started and did not reach the server.");
        return;
    }
    release_t release;
    const device_facts_t *facts = &device->facts;
    const char *problem = release_check(manifest, signature, facts->public_keys, facts->kind, facts->hardware_model,
                                        facts->software_number, &release);
    if (problem != NULL) {
        device_update_failed(device, problem);
        return;
    }
    device->updating = true;
    device->actions.update(device->actions.context, id, &release);
}

// ---------------------------------------------------------------------------------------------------------------------------
// What the server says

static bool heard_answer(device_t *device, const cJSON *result) {
    device->said = 0;
    cJSON_Delete(device->entries_said);
    device->entries_said = NULL;
    device->actions.heard(device->actions.context, number_of(result, "time", 0));
    // A device that asks by POST finds here what a link is sent as messages of their own.
    configure(device, member(result, "configuration"));
    run(device, member(result, "command"));
    update(device, member(result, "update"));
    return true;
}

static bool heard_error(device_t *device, int sending, const cJSON *error) {
    // The same message would be refused again, so what it held is given up. Any other error is the server's, and passes.
    bool is_refused = number_of(error, "code", 0) == -32602;
    if (sending == CALL) {
        end_call(device, is_refused || number_of(error, "code", 0) == -32601 ? CALL_REFUSED : CALL_LATER, NULL);
        return true;
    }
    if (is_refused) {
        device->said = 0;
        cJSON_Delete(device->entries_said);
        device->entries_said = NULL;
    }
    return is_refused && sending == REPORT;
}

static bool heard(device_t *device, const cJSON *message) {
    const char *method = text_of(message, "method");
    if (method != NULL) {
        const cJSON *id = member(message, "id");
        if (id != NULL) answer(device, id, method, member(message, "params"));
        else if (strcmp(method, "device.configure") == 0) configure(device, member(message, "params"));
        else if (strcmp(method, "device.command") == 0) run(device, member(message, "params"));
        return true;  // others belong to a newer protocol
    }
    if (device->awaited == 0 || number_of(message, "id", 0) != device->awaited) return true;

    int sending = device->sending;
    device->awaited = 0;
    device->sending = NOTHING;
    const cJSON *result = member(message, "result");
    if (result == NULL) return heard_error(device, sending, member(message, "error"));
    if (sending == CALL) {
        end_call(device, CALL_DONE, result);
        return true;
    }
    if (sending == HELLO) {
        device->greeted = true;
        device->report_seconds = (int)number_of(result, "reportSeconds", device->report_seconds);
        device->reconnect_seconds = (int)number_of(result, "reconnectSeconds", device->reconnect_seconds);
    }
    return heard_answer(device, result);
}

bool device_received(device_t *device, const char *text, size_t length) {
    cJSON *message = cJSON_ParseWithLength(text, length);
    bool goes_on = cJSON_IsObject(message) && heard(device, message);
    cJSON_Delete(message);
    return goes_on;
}
