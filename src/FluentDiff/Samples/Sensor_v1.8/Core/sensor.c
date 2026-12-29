#include "sensor.h"

int read_sample(void)
{
    return adc_read();
}
