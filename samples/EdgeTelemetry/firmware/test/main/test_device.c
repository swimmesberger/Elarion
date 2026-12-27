// What the vectors do not show: lost answers, restarts, and when to return.
#include <stdlib.h>
#include <string.h>

#include "pairing.h"
#include "readings.h"
#include "returning.h"
#include "test.h"

static const char *const no_keys[] = {NULL};
static const device_facts_t facts = {
    .kind = "edge.sensor", .software_version = "1.0.0", .software_number = 1, .hardware_model = "m", .restart_reason = "power-on",
    .public_keys = no_keys,
};

static device_t device;
static device_memory_t stored;
static bool can_store = true;
static int runs, calls;
static call_end_t last_call;

static bool remember(void *context, const device_memory_t *memory) {
    (void)context;
    if (can_store) stored = *memory;
    return can_store;
}

static void heard(void *context, int64_t time) {
    (void)context, (void)time;
}

static const char *configure(void *context, const cJSON *content) {
    (void)context;
    return cJSON_IsObject(content) ? NULL : "no content";
}

static command_outcome_t run(void *context, const char *name, const cJSON *arguments) {
    (void)context, (void)arguments;
    runs++;
    CHECK(stored.command_state == COMMAND_RUNNING);  // known before it begins
    return (command_outcome_t){.state = strcmp(name, "long") == 0 ? COMMAND_RUNNING : COMMAND_SUCCEEDED};
}

static device_answer_t answer(void *context, const char *name, const cJSON *arguments) {
    (void)context, (void)arguments;
    return (device_answer_t){.is_unknown = strcmp(name, "sensor.beep") != 0};
}

static void update(void *context, const char *id, const release_t *release) {
    (void)context, (void)id, (void)release;
}

static void called(void *context, call_end_t end, const cJSON *result) {
    (void)context, (void)result;
    calls++;
    last_call = end;
}

static const device_actions_t actions = {
    .remember = remember, .heard = heard, .configure = configure, .run = run, .answer = answer, .update = update,
    .called = called,
};

static bool receive(const char *text) {
    return device_received(&device, text, strlen(text));
}

// The next message holds the text; NULL: there is none.
static bool next_holds(const char *text) {
    char *message = device_next(&device, 1);
    bool holds = text == NULL ? message == NULL : message != NULL && strstr(message, text) != NULL;
    if (!holds) printf("  the device said %s\n", message != NULL ? message : "nothing");
    free(message);
    return holds;
}

static bool answered(void) {
    char text[128];
    snprintf(text, sizeof text, "{\"jsonrpc\":\"2.0\",\"id\":%d,\"result\":{\"time\":1785000000000}}", (int)device.last_id);
    return receive(text);
}

static bool refused(int code) {
    char text[128];
    snprintf(text, sizeof text, "{\"jsonrpc\":\"2.0\",\"id\":%d,\"error\":{\"code\":%d,\"message\":\"no\"}}", (int)device.last_id, code);
    return receive(text);
}

static void start(const char *name, const device_memory_t *memory) {
    test_name = name;
    device_free(&device);
    device_init(&device, &facts, &actions, memory);
    device_connected(&device);
    CHECK(next_holds("devices.hello"));
    CHECK(next_holds(NULL));  // it waits for the answer
    CHECK(answered());
}

static void lost_answers(void) {
    start("an answer that is lost", &(device_memory_t){.id = "a"});
    cJSON *entry = cJSON_CreateObject();
    cJSON_AddStringToObject(entry, "key", "first");
    device_add_entry(&device, entry);
    CHECK(next_holds("first"));
    entry = cJSON_CreateObject();
    cJSON_AddStringToObject(entry, "key", "second");
    device_add_entry(&device, entry);
    device_disconnected(&device);
    CHECK(next_holds(NULL));
    device_connected(&device);
    CHECK(next_holds("[{\"key\":\"first\"},{\"key\":\"second\"}]"));  // in the hello, both, in their order
    CHECK(answered());
    CHECK(next_holds(NULL));

    test_name = "a report that is refused";
    device_set_status(&device, cJSON_CreateObject());
    CHECK(next_holds("\"status\":{}"));
    CHECK(refused(-32602));
    CHECK(next_holds(NULL));  // it would be refused again

    test_name = "a report that meets a fault of the server";
    device_set_status(&device, cJSON_CreateObject());
    CHECK(next_holds("\"status\":{}"));
    CHECK(!refused(-32603));  // the caller closes the link
    device_connected(&device);
    CHECK(next_holds("\"status\":{}"));
}

static void commands(void) {
    static const char blink[] = "{\"method\":\"device.command\",\"params\":{\"id\":\"c1\",\"name\":\"blink\",\"arguments\":{}}}";
    static const char later[] = "{\"method\":\"device.command\",\"params\":{\"id\":\"c2\",\"name\":\"long\",\"arguments\":{}}}";
    start("a command that arrives twice", &(device_memory_t){.id = "a"});
    runs = 0;
    CHECK(receive(blink) && receive(blink) && runs == 1);
    CHECK(next_holds("\"succeeded\""));
    device_memory_t before = stored;
    start("the same command after a restart", &before);
    CHECK(receive(blink) && runs == 1);
    CHECK(next_holds("\"succeeded\""));
    CHECK(answered());

    test_name = "a command that takes a while";
    CHECK(receive(later) && runs == 2);
    CHECK(next_holds("\"running\""));
    device_command_ended(&device, (command_outcome_t){.state = COMMAND_SUCCEEDED});
    CHECK(answered());  // of the first report; the second is still to be said
    CHECK(next_holds("\"succeeded\""));

    test_name = "a restart in the middle of a command";
    stored.command_state = COMMAND_RUNNING;
    before = stored;
    device_free(&device);
    device_init(&device, &facts, &actions, &before);
    device_connected(&device);
    CHECK(next_holds("\"state\":\"failed\",\"error\":\"The device restarted.\""));
    CHECK(stored.command_state == COMMAND_FAILED);

    start("a command that cannot be stored", &(device_memory_t){.id = "a"});
    can_store = false;
    CHECK(receive(blink) && runs == 2);
    can_store = true;
    CHECK(next_holds("\"failed\""));
}

static void configurations(void) {
    start("a configuration that is refused", &(device_memory_t){.id = "a", .configuration = 3});
    CHECK(receive("{\"method\":\"device.configure\",\"params\":{\"version\":3,\"content\":{}}}"));
    CHECK(next_holds(NULL));  // it has that one
    CHECK(receive("{\"method\":\"device.configure\",\"params\":{\"version\":5}}"));
    CHECK(next_holds("{\"version\":5,\"error\":\"no content\"}"));
    CHECK(answered());
    device_connected(&device);
    CHECK(next_holds("\"configuration\":{\"version\":3}"));  // it runs with the one before
}

static void calls_of_the_application(void) {
    start("a call", &(device_memory_t){.id = "a"});
    calls = 0;
    CHECK(device_call(&device, "telemetry.ingest", cJSON_CreateObject()));
    cJSON *other = cJSON_CreateObject();
    CHECK(!device_call(&device, "telemetry.ingest", other));  // one at a time
    cJSON_Delete(other);
    CHECK(next_holds("telemetry.ingest"));
    device_disconnected(&device);
    CHECK(calls == 1 && last_call == CALL_LATER);
    device_connected(&device);
    CHECK(next_holds("devices.hello") && answered());
    CHECK(device_call(&device, "telemetry.ingest", cJSON_CreateObject()));
    CHECK(next_holds("telemetry.ingest") && answered());
    CHECK(calls == 2 && last_call == CALL_DONE);
}

static void questions_of_the_server(void) {
    static const char beep[] = "{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"sensor.beep\",\"params\":{}}";
    start("a question while an answer is awaited", &(device_memory_t){.id = "a"});
    device_set_status(&device, cJSON_CreateObject());
    CHECK(next_holds("devices.report"));
    CHECK(receive(beep));
    CHECK(next_holds("{\"jsonrpc\":\"2.0\",\"id\":7,\"result\":null}"));
    CHECK(device_waits(&device) && next_holds(NULL));  // the report still has no answer
    CHECK(answered() && !device_waits(&device));

    test_name = "a question that is not known";
    CHECK(receive("{\"id\":8,\"method\":\"device.command\",\"params\":{\"id\":\"c9\",\"name\":\"blink\"}}"));
    CHECK(next_holds("\"id\":8,\"error\":{\"code\":-32601"));  // not even by a name that is a message of the protocol

    test_name = "a question whose link ends";
    CHECK(receive(beep));
    device_disconnected(&device);
    CHECK(next_holds(NULL));
    device_connected(&device);
    CHECK(next_holds("devices.hello"));
}

static void nonsense(void) {
    start("what is no message", &(device_memory_t){.id = "a"});
    CHECK(!receive("[]") && !receive("{") && !receive(""));
    CHECK(receive("{}") && receive("{\"method\":\"device.dance\",\"params\":{}}") && receive("{\"method\":\"device.command\"}"));
    CHECK(receive("{\"id\":999,\"result\":{}}") && receive("{\"method\":\"device.configure\",\"params\":[]}"));
    CHECK(next_holds(NULL));
}

static void updates(void) {
    static const char offer[] =
        "{\"id\":%d,\"result\":{\"time\":1,\"update\":{\"id\":\"r1\",\"manifest\":\"{}\",\"signature\":\"AAAA\"}}}";
    char text[256];
    start("firmware that started and did not stay", &(device_memory_t){.id = "a", .update = "r1"});
    device_set_status(&device, cJSON_CreateObject());
    CHECK(next_holds("devices.report"));
    snprintf(text, sizeof text, offer, (int)device.last_id);
    CHECK(receive(text));
    CHECK(next_holds("did not reach the server"));
    snprintf(text, sizeof text, offer, (int)device.last_id);
    CHECK(receive(text));  // offered once more, and the device said already why not
    CHECK(next_holds(NULL));
}

static void readings(void) {
    test_name = "readings";
    CHECK(readings_next() == NULL);
    readings_add("signal", -60, 5000);
    CHECK(readings_next() == NULL);  // nobody knows when that was
    readings_set_time(1785000010250, 10000);
    readings_add("signal", -61.5, 11000);
    cJSON *batch = readings_next();
    char *text = cJSON_PrintUnformatted(batch);
    CHECK(strcmp(text, "{\"readings\":[{\"metric\":\"signal\",\"value\":-60,\"recordedAt\":\"2026-07-25T17:20:05.250Z\"},"
                       "{\"metric\":\"signal\",\"value\":-61.5,\"recordedAt\":\"2026-07-25T17:20:11.250Z\"}]}") == 0);
    readings_set_time(1785000099000, 12000);  // another time from the server does not change one that was taken
    cJSON *again = readings_next();
    CHECK(cJSON_Compare(batch, again, true));
    cJSON_Delete(batch);
    cJSON_Delete(again);
    free(text);
    readings_done();
    CHECK(readings_next() == NULL);

    for (int i = 0; i < READINGS_KEPT + 10; i++) readings_add("n", i, i);
    int taken = 0;
    for (cJSON *next; (next = readings_next()) != NULL; readings_done(), cJSON_Delete(next)) {
        const cJSON *items = cJSON_GetObjectItem(next, "readings");
        CHECK(cJSON_GetArraySize(items) <= READINGS_AT_ONCE);
        CHECK(cJSON_GetObjectItem(cJSON_GetArrayItem(items, 0), "value")->valueint == 10 + taken);  // the oldest were given up
        taken += cJSON_GetArraySize(items);
        // More arrive while these are on their way, and push some of them out.
        if (taken == READINGS_AT_ONCE)
            for (int i = 0; i < READINGS_AT_ONCE; i++) readings_add("n", READINGS_KEPT + 10 + i, i);
    }
    CHECK(taken == READINGS_KEPT + READINGS_AT_ONCE);

    readings_less();  // the server found a message too large
    for (int i = 0; i < READINGS_AT_ONCE; i++) readings_add("n", i, i);
    cJSON *half = readings_next();
    CHECK(cJSON_GetArraySize(cJSON_GetObjectItem(half, "readings")) == READINGS_AT_ONCE / 2);
    cJSON_Delete(half);
}

static void pairing(void) {
    test_name = "pairing";
    uint8_t random[32];
    char token[DEVICE_TOKEN_SIZE], id[DEVICE_ID_SIZE], error[64];
    for (int i = 0; i < 32; i++) random[i] = (uint8_t)(i * 8 + 3);
    pairing_token(random, token);
    CHECK(strcmp(token, "AwsTGyMrMztDS1NbY2tze4OLk5ujq7O7w8vT2-Pr8_s") == 0);
    static const char wrong[] = "{\"id\":1,\"error\":{\"code\":-32001,\"message\":\"no\",\"data\":{\"code\":\"device.code_invalid\"}}}";
    static const char fault[] = "{\"id\":1,\"error\":{\"code\":-32603,\"message\":\"no\",\"data\":{\"code\":\"internal\"}}}";
    CHECK(pairing_answer(wrong, strlen(wrong), id, error, sizeof error) == PAIRING_REFUSED);
    CHECK(strcmp(error, "device.code_invalid") == 0);
    CHECK(pairing_answer(fault, strlen(fault), id, error, sizeof error) == PAIRING_LATER);
    CHECK(pairing_answer("<html>", 6, id, error, sizeof error) == PAIRING_LATER);
}

static void returning(void) {
    test_name = "returning";
    CHECK(returning_after_status(401) == RETURN_PAIRED && returning_after_status(403) == RETURN_LATER);
    CHECK(returning_after_status(503) == RETURN_BUSY && returning_after_status(0) == RETURN_SOON);
    CHECK(returning_after_close(4001) == RETURN_NEVER && returning_after_close(1008) == RETURN_SOON);
    const int64_t now = 100 * 1000;
    returns_t returns = {0};
    CHECK(returns_now(&returns, 0));

    for (uint32_t random = 0; random < 1000; random++) {
        returns = (returns_t){.failures = 7};
        returns_after(&returns, RETURN_SOON, true, 30, now, random);  // it was greeted
        CHECK(returns.at >= now && returns.at <= now + 30 * 1000);
        // Links that open and are never greeted are failures, and the wait grows with them.
        returns_after(&returns, RETURN_SOON, false, 30, now, random);
        CHECK(returns.at <= now + 5 * 1000);
        returns_after(&returns, RETURN_SOON, false, 30, now, random);
        returns_after(&returns, RETURN_SOON, false, 30, now, random);
        CHECK(returns.at >= now + 10 * 1000 && returns.at <= now + 20 * 1000);
        for (int i = 0; i < 1000; i++) returns_again(&returns, now, random);
        CHECK(returns.at >= now + 150 * 1000 && returns.at <= now + 300 * 1000);
        CHECK(!returns_now(&returns, now) && returns_now(&returns, returns.at));

        returns = (returns_t){0};
        returns_after(&returns, RETURN_BUSY, false, 30, now, random);
        CHECK(returns.at >= now + 30 * 1000 && returns.at < now + 60 * 1000);

        // A network that comes back does not shorten what the device has to wait, and does not bring all at once.
        returns = (returns_t){0};
        returns_with_network(&returns, 30, now, random);
        CHECK(returns.at == now + (int64_t)(random % 31) * 1000);
        returns_after(&returns, RETURN_LATER, true, 30, now, random);
        returns_with_network(&returns, 30, now + 1000, random);
        CHECK(returns.at == now + 3600 * 1000);
        returns_after(&returns, RETURN_NEVER, true, 30, now, random);
        returns_with_network(&returns, 30, now + 1000, random);
        CHECK(returns.at == INT64_MAX);
    }
}

void test_device(void) {
    lost_answers();
    commands();
    configurations();
    calls_of_the_application();
    questions_of_the_server();
    nonsense();
    updates();
    readings();
    pairing();
    returning();
}
