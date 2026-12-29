#pragma once

void board_init(void);
void adc_init(int use_dma);
int adc_read(void);
void delay_ms(unsigned int ms);
void init_timer(void);
void set_baud(unsigned int rate);
void enable_uart(void);
