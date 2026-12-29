#include "uart.h"

void uart_init(void)
{
    set_baud(9600);
    enable_uart();
}
