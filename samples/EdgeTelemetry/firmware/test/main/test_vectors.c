// Plays the server's side of vectors.json: it takes what the device says in the order of the file, and answers from it.
#include <stdlib.h>
#include <string.h>

#include "pairing.h"
#include "test.h"

#define CODE "K7QF-2M9D"
#define TOKEN "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"

// A vector of what this firmware never says is left out by name, with the reason.
static const char *const left_out[] = {
    "a batch is refused",                            // it sends none
    "fields the server does not know are ignored",   // it sends none
    "replace the token",                             // it does not; pairing again gives it a new one
    "pair with a wrong code",                        // it always sends a token, the vector none; test_device.c has the answer
    "an answer nobody waits for any more",           // it answers only what it was asked
    NULL,
};

static device_t device;
static const char *begun;  // the command that takes a while

static bool remember(void *context, const device_memory_t *memory) {
    (void)context, (void)memory;
    return true;
}

static void heard(void *context, int64_t time) {
    (void)context;
    CHECK(time > 0);
}

static const char *configure(void *context, const cJSON *content) {
    (void)context;
    return strcmp(cJSON_GetObjectItem(content, "text")->valuestring, "off") == 0 ? "pin 9 is in use" : NULL;
}

static command_outcome_t run(void *context, const char *name, const cJSON *arguments) {
    (void)context;
    if (strcmp(name, "blink") == 0) return (command_outcome_t){.state = COMMAND_SUCCEEDED};
    if (cJSON_GetObjectItem(arguments, "percent")->valueint == 100)
        return (command_outcome_t){.state = COMMAND_FAILED, .error = "stuck"};
    begun = name;
    return (command_outcome_t){.state = COMMAND_RUNNING};
}

static device_answer_t answer(void *context, const char *name, const cJSON *arguments) {
    (void)context;
    if (strcmp(name, "valve.read") != 0) return (device_answer_t){.is_unknown = true};
    if (cJSON_GetObjectItem(arguments, "samples")->valueint == 100) return (device_answer_t){.error = "The sensor is broken."};
    cJSON *result = cJSON_CreateObject();
    cJSON_AddNumberToObject(result, "percent", 40);
    return (device_answer_t){.result = result};
}

static void update(void *context, const char *id, const release_t *release) {
    (void)context, (void)id, (void)release;
    CHECK(!"No vector has a release that fits.");
}

static void called(void *context, call_end_t end, const cJSON *result) {
    (void)context, (void)result;
    CHECK(end == CALL_REFUSED);
}

static char *replace(char *text, const char *from, const char *to) {
    char *at;
    while ((at = strstr(text, from)) != NULL) {
        char *longer = malloc(strlen(text) + strlen(to) + 1);
        size_t before = (size_t)(at - text);
        memcpy(longer, text, before);
        strcpy(longer + before, to);
        strcat(longer, at + strlen(from));
        free(text);
        text = longer;
    }
    return text;
}

// A message with its placeholders filled in.
static cJSON *filled(const cJSON *message) {
    char *text = cJSON_PrintUnformatted(message);
    text = replace(text, "<code>", CODE);
    text = replace(text, "<token>", TOKEN);
    text = replace(text, "<device>", "north-3");
    text = replace(text, "<command>", "0198c7e3-0a4b-7d0e-8a51-6f0c2b9d1e44");
    text = replace(text, "<release>", "0198c7e3-0a4b-7d0e-8a51-6f0c2b9d1e55");
    text = replace(text, "\"<time>\"", "1785000000000");
    cJSON *json = cJSON_Parse(text);
    free(text);
    return json;
}

// Whether the device said all that the vector says; it may say more.
static bool says(const cJSON *expected, const cJSON *said) {
    if (cJSON_IsString(expected) && strcmp(expected->valuestring, "<text>") == 0) return cJSON_IsString(said);
    if (!cJSON_IsObject(expected)) return cJSON_Compare(expected, said, true);
    const cJSON *member;
    cJSON_ArrayForEach(member, expected) {
        if (!says(member, cJSON_GetObjectItemCaseSensitive(said, member->string))) {
            printf("  %s is missing or another\n", member->string);
            return false;
        }
    }
    return true;
}

static const cJSON *hello_of(const cJSON *vector) {
    const cJSON *step;
    cJSON_ArrayForEach(step, cJSON_GetObjectItem(vector, "steps")) {
        const cJSON *method = cJSON_GetObjectItem(cJSON_GetObjectItem(step, "message"), "method");
        if (cJSON_IsString(method) && strcmp(method->valuestring, "devices.hello") == 0)
            return cJSON_GetObjectItem(cJSON_GetObjectItem(step, "message"), "params");
    }
    return NULL;
}

static const char *text_or(const cJSON *object, const char *name, const char *otherwise) {
    const char *text = cJSON_GetStringValue(cJSON_GetObjectItem(object, name));
    return text != NULL ? text : otherwise;
}

static void receive(const cJSON *message, int64_t id) {
    cJSON *answer = filled(message);
    bool is_question = cJSON_HasObjectItem(answer, "method");  // its id is the server's
    if (!is_question && cJSON_HasObjectItem(answer, "id")) cJSON_ReplaceItemInObject(answer, "id", cJSON_CreateNumber((double)id));
    char *text = cJSON_PrintUnformatted(answer);
    device_received(&device, text, strlen(text));
    free(text);
    cJSON_Delete(answer);
}

// What a person or the sensor makes the device say, where the vector shows a report without a reason.
static void say(const cJSON *message) {
    const cJSON *params = cJSON_GetObjectItem(message, "params");
    const char *method = cJSON_GetObjectItem(message, "method")->valuestring;
    if (strncmp(method, "devices.", 8) != 0) {
        CHECK(device_call(&device, method, cJSON_Duplicate(params, true)));
        return;
    }
    if (cJSON_HasObjectItem(params, "status")) device_set_status(&device, cJSON_Duplicate(cJSON_GetObjectItem(params, "status"), true));
    const cJSON *entry;
    cJSON_ArrayForEach(entry, cJSON_GetObjectItem(params, "entries")) device_add_entry(&device, cJSON_Duplicate(entry, true));
}

static void play(const cJSON *vector, const char *const *keys) {
    const cJSON *hello = hello_of(vector);
    const device_facts_t facts = {
        .kind = "greenhouse.valve", .software_number = 14, .public_keys = keys,
        .software_version = text_or(hello, "softwareVersion", "1.4.2"),
        .hardware_model = text_or(hello, "hardwareModel", "valve-r3"),
        .restart_reason = text_or(hello, "restartReason", "power-on"),
    };
    const device_actions_t actions = {
        .remember = remember, .heard = heard, .configure = configure, .run = run, .answer = answer, .update = update,
        .called = called,
    };
    device_memory_t memory = {.id = "north-3", .token = TOKEN};
    const cJSON *configuration = cJSON_GetObjectItem(hello, "configuration");
    if (configuration != NULL) memory.configuration = cJSON_GetObjectItem(configuration, "version")->valueint;
    device_init(&device, &facts, &actions, &memory);
    int64_t uptime = (int64_t)cJSON_GetNumberValue(cJSON_GetObjectItem(hello, "uptimeSeconds"));
    if (cJSON_HasObjectItem(hello, "status")) device_set_status(&device, cJSON_Duplicate(cJSON_GetObjectItem(hello, "status"), true));
    device_connected(&device);
    begun = NULL;

    if (hello == NULL) {  // the vector begins after it
        free(device_next(&device, 1));
        static const char welcome[] = "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"time\":1,\"reportSeconds\":300}}";
        CHECK(device_received(&device, welcome, strlen(welcome)));
    }

    int64_t id = 0;
    const cJSON *step;
    cJSON_ArrayForEach(step, cJSON_GetObjectItem(vector, "steps")) {
        const cJSON *message = cJSON_GetObjectItem(step, "message");
        const char *when = cJSON_GetStringValue(cJSON_GetObjectItem(step, "when"));
        if (when != NULL) {
            if (strcmp(when, "break") == 0) {
                device_disconnected(&device);
                device_connected(&device);
            }
            continue;
        }
        if (strcmp(cJSON_GetObjectItem(step, "from")->valuestring, "server") == 0) {
            receive(message, id);
            continue;
        }
        char *text = device_next(&device, uptime);
        if (text == NULL && begun != NULL) {
            cJSON *result = cJSON_CreateObject();
            cJSON_AddNumberToObject(result, "percent", 39);
            device_command_ended(&device, (command_outcome_t){.state = COMMAND_SUCCEEDED, .result = result});
            text = device_next(&device, uptime);
        }
        if (text == NULL) {
            say(message);
            text = device_next(&device, uptime);
        }
        CHECK(text != NULL);
        if (text == NULL) break;
        cJSON *said = cJSON_Parse(text);
        cJSON *expected = filled(message);
        if (cJSON_HasObjectItem(expected, "method")) {  // its id is the device's own
            cJSON_DeleteItemFromObject(expected, "id");
            id = (int64_t)cJSON_GetNumberValue(cJSON_GetObjectItem(said, "id"));
        }
        bool as_expected = says(expected, said);
        CHECK(as_expected);
        if (!as_expected) printf("  the device said %s\n", text);
        cJSON_Delete(expected);
        cJSON_Delete(said);
        free(text);
    }
    CHECK(device_next(&device, uptime) == NULL);  // nothing beyond the vector
    device_free(&device);
}

static void play_pairing(const cJSON *vector) {
    const cJSON *steps = cJSON_GetObjectItem(vector, "steps");
    char *text = pairing_request(CODE, TOKEN, "240ac4c0ffee");
    cJSON *said = cJSON_Parse(text);
    cJSON *expected = filled(cJSON_GetObjectItem(cJSON_GetArrayItem(steps, 0), "message"));
    CHECK(says(expected, said));
    cJSON_Delete(said);
    cJSON_Delete(expected);
    free(text);

    cJSON *answer = filled(cJSON_GetObjectItem(cJSON_GetArrayItem(steps, 1), "message"));
    text = cJSON_PrintUnformatted(answer);
    char id[DEVICE_ID_SIZE], error[64];
    CHECK(pairing_answer(text, strlen(text), id, error, sizeof error) == PAIRED);
    CHECK(strcmp(id, "north-3") == 0);
    cJSON_Delete(answer);
    free(text);
}

void test_vectors(void) {
    cJSON *releases = read_vectors("releases.json");
    const char *const keys[] = {cJSON_GetObjectItem(releases, "publicKey")->valuestring, NULL};
    cJSON *file = read_vectors("vectors.json");
    int left = 0;
    const cJSON *vector;
    cJSON_ArrayForEach(vector, cJSON_GetObjectItem(file, "vectors")) {
        test_name = cJSON_GetObjectItem(vector, "name")->valuestring;
        bool leave_out = false;
        for (const char *const *name = left_out; *name != NULL; name++) leave_out |= strcmp(test_name, *name) == 0;
        if (leave_out) left++;
        else if (cJSON_IsTrue(cJSON_GetObjectItem(vector, "anonymous"))) play_pairing(vector);
        else play(vector, keys);
    }
    test_name = "vectors.json";
    CHECK(left == (int)(sizeof left_out / sizeof *left_out) - 1);  // a name that is not in the file any more
    cJSON_Delete(file);
    cJSON_Delete(releases);
}
