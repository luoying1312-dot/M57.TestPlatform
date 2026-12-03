// doip_api.h
/*----------------------------------------------------------------------------
* DoIP API - 诊断通信协议接口
*
* 提供用于ISO 13400标准定义的DoIP(Diagnostics over Internet Protocol)通信的接口。
* 该API支持基于TCP/IP的车辆诊断通信，允许客户端与支持DoIP协议的ECU(电子控制单元)建立连接，
* 发送和接收诊断数据。
*
* 主要功能:
* - 支持DoIP客户端连接管理(连接、断开、重连等)
* - 路由激活和通道建立
* - 常规诊断消息发送
* - 周期性诊断消息发送
* - 消息接收和缓存管理
* - 完整的错误处理和日志记录
*
* 使用示例:
*   // 配置连接参数为命令行字符串
*   const char* connectCommand =
*      "--serverIp 192.168.1.10 --sourceAddress 0x0E80 --targetAddress 0x0E01 "
*      "--serverTcpPort 13400 --version 0x03";
*
*   // 建立连接
*   int instanceId = 0;
*   int result = DoIPClientConnect(connectCommand, &instanceId);
*   if (result == DOIP_RESULT_OK) {
*     unsigned char request[] = {0x10, 0x01}; // 默认诊断会话
*     unsigned char response[4096];
*     unsigned int length = sizeof(response);
*     result = DoIPClientRequestSync(instanceId, request, sizeof(request), response, &length);
*     // 检查 result 与响应 PDU；同一连接不要混用旧 DoIPClientSend。
*
*     // 断开连接
*     DoIPClientDisconnect(instanceId);
*   }
*
*-----------------------------------------------------------------------------
*               版 权 声 明
*-----------------------------------------------------------------------------
* 版权所有 (c) 2022 leiwei。保留所有权利。
*
* 本软件根据 MIT 许可证发布；
* 您可以在以下网址获取许可证副本：
* https://opensource.org/licenses/MIT
*
* 本软件是自由软件，您可以自由使用、修改和分发，
* 但需保留原作者版权信息和许可证声明。
*
* 作者: leiwei
* 版本: v3.5.1
* 日期: 2026-11-06
*----------------------------------------------------------------------------*/

#ifndef DOIP_API_H
#define DOIP_API_H

#ifdef _WIN32
#ifdef BUILD_DOIP_API
#ifdef __cplusplus
#define DOIP_API extern "C" __declspec(dllexport)
#else
#define DOIP_API __declspec(dllexport)
#endif
#else
#ifdef __cplusplus
#define DOIP_API extern "C" __declspec(dllimport)
#else
#define DOIP_API __declspec(dllimport)
#endif
#endif
#else
#ifdef __cplusplus
#define DOIP_API extern "C" __attribute__((visibility("default")))
#else
#define DOIP_API __attribute__((visibility("default")))
#endif
#endif

#include "doip_message.h"

/**
 * @brief 获取结果码说明及排查建议，返回只读 UTF-8 字符串，不需要释放。
 * @param result API 返回的结果码，包含路由拒绝与通用头 NACK 的细分原因。
 * @param language "zh-CN" 返回中文，其它值（含空指针）返回英文。
 */
DOIP_API const char *DoIPGetResultDescription(int result, const char *language);

/**
 * @brief 打开日志，用于调试和故障诊断
 *
 * 建议调试时使用，通常不调用此接口，会占用CPU资源和硬盘资源
 *
 * @param logFile 日志文件路径，例如：logs/doip_api.log
 * @param level 日志等级，-1:默认（1） 0:DEBUG 1:INFO 2:WARN 3:ERROR
 * @param maxSize 文件大小，范围(1~20)，单位MB，-1:默认5MB
 * @param maxFiles 文件个数，范围(1~20)，-1:默认保留10个文件
 * @return 成功返回 0，失败返回其他值
 */
DOIP_API int DoIPOpenLog(const char *logFile, int level, int maxSize, int maxFiles);

/**
 * @brief 关闭日志
 * @return 成功返回 0，失败返回其他值
 */
DOIP_API int DoIPCloseLog();

/**
 * @brief 获取当前已有连接个数（即DoIP客户端）
 * @return 客户端数量
 */
DOIP_API int DoIPClientGetSize();

/**
 * @brief 查询指定实例的连接状态
 *
 * 综合判断DoIP层连接标志和底层TCP实际连接状态。
 * 当网线断开、服务器关闭等情况发生后，此接口会返回断开状态。
 *
 * @param instanceId 连接实例ID
 * @return 1: 已连接, 0: 未连接或实例ID无效
 */
DOIP_API int DoIPClientIsConnected(int instanceId);

/**
 * @brief 建立 DoIP 客户端连接
 *
 * 连接键为服务器 IP、本地绑定 IP 和 TCP 端口；相同键会先断开旧连接。
 * 不同连接键可并行建立；同一键或句柄正在连接时返回 DOIP_RESULT_OPERATION_NOT_ALLOWED。
 * 诊断发送和完整 27 流程按实例串行，顺序不保证；不同实例独立运行。
 * 读取和清空接收队列不等待诊断事务。多线程读取为竞争消费，不是广播订阅。
 * 各调用线程须使用独立的输出缓冲区；断开前协调后续调用，避免句柄复用造成误操作。
 *
 * @param commands 命令行格式的连接参数，用于配置 DoIP 客户端连接。
 *                 参数以键值对形式提供，格式为 "--key value"，多个参数之间以空格分隔。
 *                 必需参数：
 *                   --serverIp <IP地址>        - 服务器 IP 地址（例如：192.168.1.100）
 *                   --sourceAddress <地址>     - 源逻辑地址，支持十六进制（例如：0x0E00）或十进制
 *                   --targetAddress <地址>     - 目标逻辑地址，支持十六进制（例如：0xBBBB）或十进制
 *                 可选参数：
 *                   --bindLocalIp <IP地址>     - 本地绑定 IP 地址（默认：空）
 *                   --serverTcpPort <端口>     - 服务器 TCP 端口（默认：13400）
 *                   --version <版本号>         - DoIP 协议版本（默认：0x02）。
 *                                                    0x00 为保留值；0x01 对应 ISO 13400-2:2010；
 *                                                    0x02 对应 ISO 13400-2:2012；0x03 对应 ISO 13400-2:2019。
 *                                                    当前库按传入的 8 位值生成协议头，需与 ECU 版本一致。
 *                   --routingActivation <true/false> - 是否需要路由激活（默认：true）
 *                   --activationType <类型>    - 路由激活类型（默认：0）
 *                   --useOEMSpecific <true/false> - 是否使用 OEM 特定数据（默认：false）
 *                   --oemSpecific <字节1>,<字节2>,<字节3>,<字节4> - OEM 特定数据（默认：0x00,0x00,0x00,0x00）
 *                   --futureStandardization <字节1>,<字节2>,<字节3>,<字节4> - 未来标准化数据
 *                   --routingActivationWaitTime <毫秒> - 路由激活等待时间（默认：2000）
 *                   --diagnoseResponseWaitTime <毫秒> - 诊断响应等待时间（默认：2000）
 *                   --responsePendingWaitTime <毫秒> - 匹配 NRC 0x78 后的请求总时限（0 沿用原时限，最大 600000）
 *                   --aliveCheckResponse <true/false> - 是否响应活跃检查（默认：true）
 *                   --timeout <毫秒>           - 连接超时时间（默认：2000）
 *                   --reconnectFlag <true/false> - 是否启用自动重连（默认：true）
 *                   --traceMessages <true/false> - 可选完整收发帧日志，默认 false。
 *                     启用时 Read 输出完整 DoIP 头和负载，reserved=1(TX)/2(RX)，reserved2=原帧长；
 *                     单帧最多保留 64 KiB，超出时依原帧长标记截断，分片按 package_count/number 重组。
 *                     此选项不影响 Request/ReadResponse 事务接口。
 *                   --readUDS <true/false>     - 是否只输出UDS消息（默认：true）
 *                   安全算法通过 DoIPClientSetConfig 设置，配置后普通 Send 的 27 奇数子功能自动解锁。
 *                 示例：
 *                   "--serverIp 192.168.1.100 --sourceAddress 0x0E80 --targetAddress 0x0E01 "
 *                   "--serverTcpPort 13400 --timeout 3000 --reconnectFlag true --readUDS true"
 * @param instanceId 输出参数，成功时存储分配的实例 ID
 * @return 成功返回 DOIP_RESULT_OK，失败返回其他 DOIP_RESULT 值
 */
DOIP_API int DoIPClientConnect(const char* commands, int* instanceId);

/**
 * @brief 使用指定的ID建立DoIP客户端连接
 *
 * 如果指定的ID已被使用，会先自动断开旧连接，再使用该ID建立新连接。
 *
 * @param instanceId 用户指定的实例ID
 * @param commands 命令行格式的连接参数 (与 DoIPClientConnect 相同)
 * @return 成功返回 DOIP_RESULT_OK。失败返回其他 DOIP_RESULT 值。
 */
DOIP_API int DoIPClientConnectWithId(int instanceId, const char* commands);

/**
 * @brief 断开 DoIP 客户端连接
 * @param instanceId 连接实例ID
 * @return 成功返回 DOIP_RESULT_OK，失败返回其他 DOIP_RESULT 值
 */
DOIP_API int DoIPClientDisconnect(int instanceId);

/**
 * @brief 同步物理诊断：等待完整的最终 UDS 响应，而非仅等待 DoIP ACK。
 * 同一实例的请求串行执行，不同实例独立；各调用线程使用独立输出缓冲区。
 * responseLength 输入容量、输出实际/所需长度；容量不足返回 BUFFER_TOO_SMALL，诊断已经执行。
 * 默认在 diagnoseResponseWaitTime 总时限内等待；配置 responsePendingWaitTime 后，仅匹配的 NRC 78
 * 可将本次请求切换到较长的处理总时限（从请求开始计时）。重复 78 不会继续顺延，无响应不延长。
 * 最终负响应返回 UDS_NEGATIVE_RESPONSE 并输出原始 UDS 字节；自动 27 返回最终解锁响应。
 * 抑制正响应的请求在 ACK 后成功返回，响应长度为 0。新接口的输出不受 readUDS 配置影响。
 * 收到匹配 NRC 78 后等待超时仅结束本次请求；未收到匹配 NRC 78 的响应超时仍会使连接失效。
 * 同一连接不可混用旧 Send/SendEx 与新 Request 接口，混用返回 OPERATION_NOT_ALLOWED。
 * 原始 Read/ClearMessages 可用于日志，不会消费新接口的响应。
 */
DOIP_API int DoIPClientRequestSync(int instanceId, const unsigned char* request, unsigned int requestLength,
                                 unsigned char* response, unsigned int* responseLength);
/** @brief 同步诊断的目标地址覆盖；commands 仅支持 --targetAddress 0x0E01，空串使用默认地址。 */
DOIP_API int DoIPClientRequestSyncEx(int instanceId, const unsigned char* request, unsigned int requestLength,
                                   unsigned char* response, unsigned int* responseLength, const char* commands);
/**
 * @brief 复制请求入队后立即返回；成功入队不代表 ECU 诊断成功，结果通过 ReadResponse 获取。
 * 每实例最多 64 个尚未读取结果的异步请求，请求和结果缓存各最多 16 MiB。
 * 超限返回 QUEUE_FULL；已接收的请求仍逐条返回结果，结果字节缓存不足时该条返回 QUEUE_FULL。
 * 单实例按成功入队顺序执行；多线程入队顺序以库实际接收为准。
 */
DOIP_API int DoIPClientRequestAsync(int instanceId, const unsigned char* request, unsigned int requestLength);
/** @brief 异步诊断的目标地址覆盖；commands 与 RequestSyncEx 一致。 */
DOIP_API int DoIPClientRequestAsyncEx(int instanceId, const unsigned char* request, unsigned int requestLength,
                                    const char* commands);
/**
 * @brief 按入队顺序读取一条异步请求的最终结果，timeoutMs=0 时立即尝试读取。
 * 无结果返回 NO_READ_DATA；失败结果也会读取并返回相应错误码，负响应字节仍可获取。
 * length 输入容量、输出实际/所需长度；BUFFER_TOO_SMALL 不移除结果，可扩容后重试。
 * 多线程读取是竞争消费，建议每实例由一个线程统一读取并分发。
 */
DOIP_API int DoIPClientReadResponse(int instanceId, unsigned char* response, unsigned int* length,
                                  unsigned int timeoutMs);
/** @brief 清除尚未执行的异步请求和已完成结果；不取消正在执行的请求。断开连接可中止等待。 */
DOIP_API int DoIPClientClearAsyncQueues(int instanceId);

/**
 * @brief 发送诊断消息（使用连接时配置的默认 targetAddress）
 * @deprecated 后续版本可能弃用；新程序请使用 DoIPClientRequestSync 或 RequestAsync/ReadResponse。
 * 配置算法后，两字节 27 + 奇数子功能 01～7D 自动执行完整解锁，并等待最终响应；
 * 未配置时保持透传。普通请求成功表示 DoIP ACK，UDS 响应通过 Read 获取。
 * 同一实例的发送串行，不同实例独立运行。
 * @param instanceId 连接实例ID
 * @param userData 用户数据（诊断消息内容）
 * @param userDataLength 用户数据长度
 * @return 成功返回 DOIP_RESULT_OK，失败返回其他 DOIP_RESULT 值
 */
DOIP_API int DoIPClientSend(int instanceId,
                                  const unsigned char* userData,
                                  unsigned int userDataLength);

/**
 * @brief 使用字符串参数扩展单次诊断发送配置
 * @deprecated 后续版本可能弃用；新程序请使用 DoIPClientRequestSyncEx 或 RequestAsyncEx。
 * @param instanceId 连接实例ID
 * @param userData 用户数据（诊断消息内容）
 * @param userDataLength 用户数据长度
 * @param commands 发送参数，当前支持例如：
 *                 --targetAddress 0x0E3E
 *                 未传入命令或未指定 --targetAddress 时将回退为默认 DoIPClientSend 行为
 * @return 成功返回 DOIP_RESULT_OK，失败返回其他 DOIP_RESULT 值
 */
DOIP_API int DoIPClientSendEx(int instanceId,
                              const unsigned char* userData,
                              unsigned int userDataLength,
                              const char* commands);

/**
 * @brief 开始周期性发送诊断消息（使用连接时配置的默认 targetAddress）
 * @param instanceId 连接实例ID
 * @param userData 用户数据（诊断消息内容）
 * @param userDataLength 用户数据长度
 * @param periodMs 周期时间，单位毫秒
 * @param periodId 输出参数，成功时存储周期任务ID
 * @return 成功返回 DOIP_RESULT_OK，失败返回其他 DOIP_RESULT 值
 */
DOIP_API int DoIPClientPeriodSend(int instanceId,
                                       const unsigned char* userData,
                                       unsigned int userDataLength,
                                       unsigned int periodMs,
                                       int* periodId);

/**
 * @brief 使用字符串参数扩展周期诊断发送配置
 * @param instanceId 连接实例ID
 * @param userData 用户数据（诊断消息内容）
 * @param userDataLength 用户数据长度
 * @param commands 周期发送参数，支持例如：
 *                 --periodMs 2000 --targetAddress 0x0E3E
 * @param periodId 输出参数，成功时存储周期任务ID
 * @return 成功返回 DOIP_RESULT_OK，失败返回其他 DOIP_RESULT 值
 */
DOIP_API int DoIPClientPeriodSendEx(int instanceId,
                                    const unsigned char* userData,
                                    unsigned int userDataLength,
                                    const char* commands,
                                    int* periodId);

/**
 * @brief 停止周期性发送诊断消息
 * @param instanceId 连接实例ID
 * @param periodId 周期任务ID， 特殊值 -1 表示停止所有周期诊断消息
 * @return 成功返回 DOIP_RESULT_OK，失败返回其他 DOIP_RESULT 值
 */
DOIP_API int DoIPClientPeriodStop(int instanceId, int periodId);

/**
 * @brief 读取接收到的DoIP消息
 * 原始消息读取接口保留用于日志；诊断收发建议改用 RequestSync 或 RequestAsync/ReadResponse。
 * 旧 Send/Read 诊断调用流程后续可能弃用；新程序不要依靠此接口配对完整诊断结果。
 * @param instanceId 连接实例ID
 * @param messages 消息数组，用于存储读取的消息
 * @param maxCount 最大读取消息数量
 * @param actualCount 输出参数，实际读取的消息数量
 * @return 成功返回 DOIP_RESULT_OK，失败返回其他 DOIP_RESULT 值
 */
DOIP_API int DoIPClientRead(int instanceId,
                                  DoIPOutputMessage* messages,
                                  int maxCount,
                                  int* actualCount);

/**
 * @brief 清空消息缓存
 * @param instanceId 连接实例ID
 * @return 成功返回 DOIP_RESULT_OK，失败返回其他 DOIP_RESULT 值
 */
DOIP_API int DoIPClientClearMessages(int instanceId);

/**
 * @brief 更新实例的 27 算法和 3E 周期配置，未指定的项保持当前值。
 * @param commands 命令字符串，支持以下选填参数：
 *   --algoType canoe|custom_u32|sm4_ecb|aes128_ecb|aes_cmac|hmac_sha256
 *   --builtinKey <hex>；外部算法使用 --dllPath、--functionName、--variant、--seedByteOrder、--keyByteOrder。
 *   --algoType none：清除算法，恢复 27 透传。设置算法时需同时提供该算法完整参数。
 *   --testerPresentInterval <ms>：0 关闭，正值开启/更新（初始为 0，关闭）。
 *   --testerPresentSubFunc <hex>：00 要求回复，80 抑制正响应（初始为 80）。
 * 配置式 3E 与同一目标的手动周期 3E 共用一个任务，后设置覆盖；PeriodStop(-1) 停止所有任务。
 * 已开始的 27 使用配置快照；配置不等待诊断事务。算法无效返回错误且保留原配置。
 */
DOIP_API int DoIPClientSetConfig(int instanceId, const char* commands);

/** @brief 离线算钥，无需连接 ECU。commands 与 DoIPClientSetConfig 的安全算法参数一致。
 * requestLevel 为奇数子功能 0x01～0x7D；seedLength 上限为 4095。
 * keyLength 输入容量，输出实际/所需长度；容量不足返回 DOIP_RESULT_INVALID_PARAMETER。
 * 内置算法可多线程调用，各线程须使用独立缓冲区。
 */
DOIP_API int DoIPCalculateKey(const char* commands, unsigned int requestLevel,
    const unsigned char* seed, unsigned int seedLength,
    unsigned char* key, unsigned int* keyLength);

#endif // DOIP_API_H
