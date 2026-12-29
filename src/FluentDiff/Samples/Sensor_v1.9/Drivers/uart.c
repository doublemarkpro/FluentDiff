#include "uart.h"

void uart_init(void)
{
    set_baud(115200);
    enable_uart();
}
