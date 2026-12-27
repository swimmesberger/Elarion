// A test is a function; CHECK notes a failure and goes on.
#pragma once

#include <stdbool.h>
#include <stdio.h>

#include "device.h"

extern const char *test_name;
extern int test_checks, test_failures;

#define CHECK(condition) check((condition), #condition, __FILE__, __LINE__)

static inline void check(bool condition, const char *text, const char *file, int line) {
    test_checks++;
    if (condition) return;
    test_failures++;
    printf("%s:%d: %s: %s\n", file, line, test_name, text);
}

cJSON *read_vectors(const char *file);

void test_vectors(void);
void test_releases(void);
void test_device(void);
