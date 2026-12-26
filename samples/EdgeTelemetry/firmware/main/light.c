#include "light.h"

#include "driver/gpio.h"
#include "esp_timer.h"
#include "events.h"
#include "sdkconfig.h"

#define LIGHT ((gpio_num_t)CONFIG_SENSOR_LIGHT_GPIO)
#define HALF_US (250 * 1000)

static esp_timer_handle_t timer;
static int halves;

static void turn(void *context) {
    (void)context;
    halves--;
    gpio_set_level(LIGHT, halves > 0 && halves % 2 != 0);
    if (halves > 0) return;
    esp_timer_stop(timer);
    event_post((event_t){.type = EVENT_LIGHT_DONE});
}

void light_init(void) {
    ESP_ERROR_CHECK(gpio_reset_pin(LIGHT));
    ESP_ERROR_CHECK(gpio_set_direction(LIGHT, GPIO_MODE_OUTPUT));
    ESP_ERROR_CHECK(esp_timer_create(&(esp_timer_create_args_t){.callback = turn, .name = "light"}, &timer));
}

bool light_blink(int seconds) {
    halves = seconds * 4;
    return esp_timer_start_periodic(timer, HALF_US) == ESP_OK;
}
