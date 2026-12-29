"use strict";
// Derived from FluentFind 197caed, app/ThemeScheme.cs and app/Appearance.cs.
// Frame, input, header, paper, stripe endpoint, text, secondary text, accent.
const colors = [
 ["经典",0,"F4F5F7 FFFFFF F7F8FA FFFFFF E6E9EE 1A1B1D 535A65 0067B9","202124 303134 292B2F 232428 3B3E45 F5F6F8 C4C8D0 80C8FF"],
 ["海风",2,"D8ECF9 F9FDFF E0F0FC F7FCFF D1E8F8 102D43 38576C 006D91","0D2035 1C3851 172F49 0F2238 203F5C E5F6FF B1CDE2 63D6FF"],
 ["青瓷",1,"D7F0EB F8FFFC E0F3EF F6FDFB CCEAE3 113732 385C57 00776C","102827 22413E 1A3534 102523 204440 E0F8F4 AFD2CA 58DECA"],
 ["松林",3,"DFEBD9 FBFFF8 E6F0E0 FAFDF7 DBE8D3 20351E 435D40 32733E","18291C 2A4230 253A2B 16261B 2B4733 ECF8E8 BCD2B8 8EDB91"],
 ["暖砂",2,"F4E6CB FFFCF5 F7EEDC FFFBF2 F0DFC2 3D2C1D 67513B A64F00","30251D 49382A 3C2E22 282019 463627 FFF2DB DFC8AA FFB762"],
 ["樱花",1,"F9DFE7 FFFAFB FBE9EF FFFAFB F6DDE6 41232F 704656 B32557","331D2B 4A2E3E 3D2634 2A1A25 493042 FFEAF3 E0BDCD FF90B7"],
 ["紫藤",2,"E8E0FA FCFAFF F0EBFB FCFAFF E2DAF5 2D2342 594C70 7140BB","251D3C 3B3154 302746 201A31 3D3157 F4EBFF D0C4E8 C3A1FF"],
 ["石墨",3,"E0E3E8 FDFEFF E9ECF0 F9FAFC DADFE5 1E242C 424D5B 485B74","101113 27292D 202226 131417 2F3239 F5F5F6 C1C4CB B6C8DE"]
];
const roots=['D:\\Firmware\\Sensor_v1.8','D:\\Firmware\\Sensor_v1.9'];
// A single string is a context row. A pair contains the before and after texts.
// Brackets « » enclose an inline change for the prototype only.
const examples={
 "Core/config.h":[
  "#ifndef SENSOR_CONFIG_H","#define SENSOR_CONFIG_H","",'#include "board.h"',"",
  "// 采样控制","#define ADC_CHANNELS      4","#define ADC_BITS          12",
  ["#define PERIOD_MS         «500»","#define PERIOD_MS         «200»"],
  ["#define FILTER_WINDOW     «8»","#define FILTER_WINDOW     «16»"],
  "","// 串口通信","#define UART_BAUD         115200","#define FRAME_BYTES       64",
  [null,"#define USE_DMA           «1»"],"","// 重试与超时",
  ["#define TIMEOUT_MS        «1000»","#define TIMEOUT_MS        «1500»"],
  "#define MAX_RETRIES       3","",
  ["#define LOG_ENABLED       1«··»","#define LOG_ENABLED       1"],
  "","#endif  // SENSOR_CONFIG_H"],
 "Core/main.c":['#include "config.h"','#include "sensor.h"',"","int main(void)","{","    board_init();",["    adc_init(«0»);","    adc_init(«USE_DMA»);"],"    while (1) {","        read_sample();","        delay_ms(PERIOD_MS);","    }","}"],
 "Core/sensor.c":['#include "sensor.h"',"","int read_sample(void)","{","    return adc_read();","}"],
 "Core/calibrate.c":[[null,"int calibrate(int raw)"],[null,"{"],[null,"    return raw - 3;"],[null,"}"]],
 "Drivers/uart.c":['#include "uart.h"',"","void uart_init(void)","{",["    set_baud(«9600»);","    set_baud(«115200»);"],"    enable_uart();","}"],
 "Drivers/uart.h":["#pragma once","void uart_init(void);"],
 "Drivers/legacy.c":[["void legacy_init(void)",null],["{",null],["    init_timer();",null],["}",null]],
 "MDK/Sensor.uvprojx":["<Target>","  <TargetName>Sensor</TargetName>",["  <Define>USE_ADC«»</Define>","  <Define>USE_ADC«,USE_DMA»</Define>"],"</Target>"],
 "Release/Sensor.hex":["08001230   10 20 01 08  00 00 00 00",["08001240   «F4 01» 00 00  00 00 00 00","08001240   «C8 00» 00 00  00 00 00 00"],"08001250   00 20 03 28  01 D1 02 20","08001A00   13 4A 11 68  0A 43 02 60",["08001A08   10 B5 «00» 21  00 F0 06 F8","08001A08   10 B5 «01» 21  00 F0 06 F8"]],
 "Release/Sensor.map":["Program Size",["  Code      «28,160» B","  Code      «28,480» B"],"  RO-data    1,024 B","  RW-data       96 B",["  ZI-data    «2,048» B","  ZI-data    «2,112» B"]],
 "README.md":["# Sensor","",["采样周期为 «500» ms。","采样周期为 «200» ms。"]],
 "Objects/main.o":[["00000000   5A «FC» 00 00","00000000   5A «0A» 00 00"]],
 "Objects/main.d":["main.o: main.c config.h"],
 "Objects/uart.o":[["00000000   00 «08» 30 00","00000000   00 «12» 30 00"]]
};
const items=[
 ["Core/config.h","diff","1.2 KB","1.3 KB","源码 · 中文编码不同，已按左右两侧分别解码"],
 ["Core/main.c","diff","5.4 KB","5.4 KB","大小和修改时间相同，内容不同"],
 ["Core/sensor.c","same","3.1 KB","3.1 KB","两份文件的原始字节相同"],
 ["Core/calibrate.c","right",null,"842 B","仅存在于一侧，可打开查看内容"],
 ["Drivers/uart.c","diff","4.5 KB","4.6 KB","串口驱动 · 波特率变化"],
 ["Drivers/uart.h","same","652 B","652 B","修改日期不同，原始字节相同"],
 ["Drivers/legacy.c","left","1.8 KB",null,"仅存在于一侧，可打开查看内容"],
 ["MDK/Sensor.uvprojx","diff","19.5 KB","19.6 KB","Keil 工程 · 编译宏变化"],
 ["Release/Sensor.hex","diff","81.5 KB","82.4 KB","固件 · 可按实际地址查看 Intel HEX 差异"],
 ["Release/Sensor.map","diff","92.3 KB","93.1 KB","Keil MAP · 可查看内存用量变化"],
 ["Objects/main.o","diff","9.5 KB","9.7 KB","编译中间文件 · 二进制"],
 ["Objects/main.d","same","1.0 KB","1.0 KB","编译中间文件 · 依赖"],
 ["Objects/uart.o","diff","5.1 KB","5.3 KB","编译中间文件 · 二进制"],
 ["README.md","diff","2.4 KB","2.4 KB","Markdown · 采样参数变化"],
 ["build.log","error","—","7.1 KB","无法读取基准版本，无法判定内容是否相同"]
].map(([path,status,a,b,note],i)=>({
 path,status,sizes:[a,b],note,group:path.includes('/')?path.split('/')[0]:'',
 name:path.split('/').at(-1),
 dates:['12-22  '+(i%2?'15:42':'15:36'),i===1||i===2?'12-22  '+(i===1?'15:42':'15:36'):'12-28  '+(i%2?'18:20':'18:24')]
}));
