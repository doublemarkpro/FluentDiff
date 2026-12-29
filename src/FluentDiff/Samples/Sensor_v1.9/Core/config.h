#ifndef SENSOR_CONFIG_H
#define SENSOR_CONFIG_H

#include "board.h"

// 采样控制
#define ADC_CHANNELS      4
#define ADC_BITS          12
#define PERIOD_MS         200
#define FILTER_WINDOW     16

// 串口通信
#define UART_BAUD         115200
#define FRAME_BYTES       64
#define USE_DMA           1

// 重试与超时
#define TIMEOUT_MS        1500
#define MAX_RETRIES       3

#define LOG_ENABLED       1

#endif  // SENSOR_CONFIG_H
