#include "config.h"
#include "sensor.h"

int main(void)
{
    board_init();
    adc_init(USE_DMA);  // ADC mode
    while (1) {
        read_sample();
        delay_ms(PERIOD_MS);
    }
}
