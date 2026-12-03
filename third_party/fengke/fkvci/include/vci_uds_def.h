/**
 * @file vci_uds_def.h
 * @brief 定义 VCI UDS 库对外公开且兼容 C 语言的数据结构和结果码。
 *
 * 本头文件供 VCI UDS 库的外部调用方使用，提供解释 UDS 操作结果所需的定义，
 * 不暴露库的内部实现细节。
 *
 * 作者：leiwei，邮箱：ctrlfrmb@gmail.com
 * 版权所有 (c) 2025。保留所有权利。
 */

#ifndef VCI_UDS_DEF_H
#define VCI_UDS_DEF_H

#ifdef __cplusplus
extern "C" {
#endif

/*
 * 为确保 UDS 结果码唯一且不与其他模块（例如 VCI）冲突，基础值直接采用
 * ISO 15765 标准编号。这种方式简单、易读，并适用于不同整数位宽。
 */
#define VCI_UDS_ERROR_BASE   (-15765)
#define VCI_UDS_WARNING_BASE ( 15765)


/**
 * @brief ISO 15765-2 单条 UDS 消息支持的最大载荷长度。
 * 该长度受首帧 12 位长度字段限制（0xFFF = 4095）。
 */
#define VCI_UDS_MAX_PAYLOAD_SIZE 4095U

/**
 * @brief 基于 ISO 15765-2 定义 VCI UDS 操作结果码。
 *
 * 约定：
 * - 0：操作成功。
 * - 负值（例如 -15765 - 101）：导致操作终止的错误。
 * - 正值（例如 15765 + 304）：警告，或带有特殊状态的成功结果。
 */
typedef enum {
    /* =========================================================================
     * == 正值：警告或带状态的成功结果
     * ========================================================================= */

    /**
     * @brief 调用方提供的响应缓冲区不足以容纳完整数据。
     * 缓冲区中已写入截断后的响应，读取函数的 `response_len` 参数返回所需长度。
     */
    VCI_UDS_RESULT_BUFFER_TOO_SMALL = VCI_UDS_WARNING_BASE + 304,


    /* =========================================================================
     * == 0：成功
     * ========================================================================= */

    /** @brief 操作成功完成，并收到 ECU 的正响应。 */
    VCI_UDS_RESULT_OK = 0,


    /* =========================================================================
     * == 负值：错误
     * ========================================================================= */

    /* --- 通用协议错误（偏移 1xx）--- */
    /**
     * @brief ECU 返回否定响应码（NRC）。
     * 具体 NRC 值位于响应载荷的第 3 个字节。
     */
    VCI_UDS_RESULT_NEGATIVE_RESPONSE = VCI_UDS_ERROR_BASE - 101,

    /**
     * @brief ECU 返回正响应，但服务 ID 或子功能与请求不匹配，
     * 或当前步骤的数据格式无效。
     */
    VCI_UDS_RESULT_UNEXPECTED_RESPONSE = VCI_UDS_ERROR_BASE - 102,

    /* --- ISO-TP 层错误（偏移 2xx）--- */
    /** @brief 等待 ECU 的首个响应帧（SF 或 FF）超时（N_As/P2）。 */
    VCI_UDS_RESULT_TIMEOUT_A = VCI_UDS_ERROR_BASE - 201,

    /** @brief 等待 ECU 流控帧（FC）超时（N_Bs）。 */
    VCI_UDS_RESULT_TIMEOUT_BS = VCI_UDS_ERROR_BASE - 202,

    /** @brief 等待 ECU 连续帧（CF）超时（N_Cr）。 */
    VCI_UDS_RESULT_TIMEOUT_CR = VCI_UDS_ERROR_BASE - 203,

    /** @brief 收到 NRC 0x78（响应挂起）后等待最终响应超时（N_Ar/P2*）。 */
    VCI_UDS_RESULT_TIMEOUT_P2_STAR = VCI_UDS_ERROR_BASE - 204,

    /** @brief ECU 返回状态为“溢出”的流控帧。 */
    VCI_UDS_RESULT_FC_OVERFLOW = VCI_UDS_ERROR_BASE - 205,

    /** @brief 收到序号错误的连续帧。 */
    VCI_UDS_RESULT_SEQUENCE_ERROR = VCI_UDS_ERROR_BASE - 206,

    /** @brief 收到与当前状态不匹配的 ISO-TP 帧类型。 */
    VCI_UDS_RESULT_UNEXPECTED_FRAME = VCI_UDS_ERROR_BASE - 207,

    /** @brief 收到 NRC 0x78（响应挂起）的次数超过调用方配置上限。 */
    VCI_UDS_RESULT_NRC78_LIMIT_EXCEEDED = VCI_UDS_ERROR_BASE - 208,

    /* --- API 与调用方错误（偏移 3xx）--- */
    /** @brief 底层 CAN 报文发送失败。 */
    VCI_UDS_RESULT_SEND_FAILED = VCI_UDS_ERROR_BASE - 301,

    /** @brief 请求载荷超过 ISO-TP 支持的最大长度（4095 字节）。 */
    VCI_UDS_RESULT_PAYLOAD_TOO_LARGE = VCI_UDS_ERROR_BASE - 302,

    /** @brief 函数参数无效（例如传入空指针）。 */
    VCI_UDS_RESULT_INVALID_PARAM = VCI_UDS_ERROR_BASE - 303,

    /** @brief UDS 实例 ID 无效或不存在。 */
    VCI_UDS_RESULT_INVALID_UDS_ID = VCI_UDS_ERROR_BASE - 305,

    /** @brief 解析或应用配置失败。 */
    VCI_UDS_RESULT_CONFIG_FAILED = VCI_UDS_ERROR_BASE - 306,

    /** @brief UDS 实例数量已达到上限。 */
    VCI_UDS_RESULT_INSTANCE_LIMIT_EXCEEDED = VCI_UDS_ERROR_BASE - 307,

    /** @brief 操作已被调用方请求中止。 */
    VCI_UDS_RESULT_ABORTED = VCI_UDS_ERROR_BASE - 308,

    /* --- 异步操作错误（偏移 4xx）--- */
    /** @brief 异步 `readResponse` 调用时，响应队列中没有可读取的响应。 */
    VCI_UDS_RESULT_NO_RESPONSE_IN_QUEUE = VCI_UDS_ERROR_BASE - 401,

    /** @brief 异步请求队列已满，本次请求未入队。 */
    VCI_UDS_RESULT_QUEUE_FULL = VCI_UDS_ERROR_BASE - 402,

    /* --- 库内部错误（偏移 5xx）--- */
    /** @brief 库内部发生逻辑错误。 */
    VCI_UDS_RESULT_INTERNAL_ERROR = VCI_UDS_ERROR_BASE - 501,
    /** @brief VCI 设备尚未打开。 */
    VCI_UDS_RESULT_DEVICE_NOT_OPEN = VCI_UDS_ERROR_BASE - 502,

    /* --- 安全访问错误（偏移 6xx）--- */
    /** @brief 安全算法配置缺失或不完整（例如未设置 DLL 路径）。 */
    VCI_UDS_RESULT_SECURITY_CONFIG_FAILED = VCI_UDS_ERROR_BASE - 601,
    /** @brief 加载安全算法 DLL 失败。 */
    VCI_UDS_RESULT_SECURITY_DLL_LOAD_FAILED = VCI_UDS_ERROR_BASE - 602,
    /** @brief 在安全算法 DLL 中未找到指定函数。 */
    VCI_UDS_RESULT_SECURITY_FUNC_NOT_FOUND = VCI_UDS_ERROR_BASE - 603,
    /** @brief 安全算法 DLL 中的函数返回错误。 */
    VCI_UDS_RESULT_SECURITY_ALGO_FAILED = VCI_UDS_ERROR_BASE - 604,
    /** @brief ECU 对种子请求返回的响应无效。 */
    VCI_UDS_RESULT_SECURITY_INVALID_SEED = VCI_UDS_ERROR_BASE - 605,

    /* --- 文件 I/O 与刷写错误（偏移 8xx）--- */
    /** @brief 打开、读取或解析固件文件失败。 */
    VCI_UDS_RESULT_FILE_IO_ERROR = VCI_UDS_ERROR_BASE - 801,
    /** @brief 本地 CRC 计算不匹配，或 ECU 报告非 NRC 类型的校验失败。 */
    VCI_UDS_RESULT_CRC_MISMATCH = VCI_UDS_ERROR_BASE - 802,

    /* --- 日志错误（偏移 10xx）--- */
    /** @brief 配置或启动文件日志失败。 */
    VCI_UDS_RESULT_CONFIG_LOGGER_FAILED = VCI_UDS_ERROR_BASE - 1001,

} VciUdsResultCode;

/** @brief 当前或最近一次物理 UDS 请求的状态。 */
typedef enum {
    /** @brief 尚未提交物理请求。 */
    VCI_UDS_REQUEST_IDLE = 0,
    /** @brief 异步请求已入队但尚未开始执行。 */
    VCI_UDS_REQUEST_QUEUED = 1,
    /** @brief 请求已发送，正在等待 ECU 响应。 */
    VCI_UDS_REQUEST_WAITING = 2,
    /** @brief ECU 已返回 NRC 0x78，仍在处理请求。 */
    VCI_UDS_REQUEST_RESPONSE_PENDING = 3,
    /** @brief 请求成功完成，最终响应可供读取。 */
    VCI_UDS_REQUEST_COMPLETED = 4,
    /** @brief 请求因超时、传输错误或最终否定响应而失败。 */
    VCI_UDS_REQUEST_FAILED = 5,
    /** @brief 请求已被 FkVciAbortUdsService() 取消。 */
    VCI_UDS_REQUEST_ABORTED = 6
} VciUdsRequestState;

#pragma pack(push, 4)

/** @brief 当前或最近一次物理 UDS 请求的状态快照。 */
typedef struct {
    /** @brief 当前请求状态，取值参见 VciUdsRequestState。 */
    int state;

    /** @brief 最终结果码；请求进行中时为 VCI_UDS_RESULT_OK。 */
    int result_code;

    /** @brief 当前请求累计收到的 NRC 0x78 数量。 */
    unsigned int nrc78_count;

    /** @brief 请求执行耗时，单位为毫秒。 */
    unsigned int elapsed_ms;

    /** @brief 最近收到的 NRC；尚未收到 NRC 时为 0。 */
    unsigned char last_nrc;

    /** @brief 为后续扩展预留，调用方必须忽略这些字节。 */
    unsigned char reserved[3];
} VciUdsRequestStatus;

/**
 * @struct VciUdsFunctionalResponseData
 * @brief 保存功能寻址请求期间某个 ECU 返回的一条完整响应。
 *
 * 本结构体用于从功能响应队列中读取数据，包含响应 ECU 的源地址和完整数据载荷。
 *
 * @warning 由于包含固定长度数据缓冲区，本结构体大小约为 4 KB。请避免在栈上创建
 *          大型结构体数组，以免栈溢出；建议在栈上仅创建单个实例，或在堆上分配。
 */
typedef struct {
    /** @brief 发送该响应的 ECU CAN ID（例如 0x7E8）。 */
    unsigned int source_address;

    /** @brief 实际接收的数据载荷长度，单位为字节。 */
    unsigned int data_len;

    /** @brief 保存接收数据载荷的缓冲区。 */
    unsigned char data[VCI_UDS_MAX_PAYLOAD_SIZE];

    unsigned char reserve;  // 用于 4 字节对齐

} VciUdsFunctionalResponseData;

#pragma pack(pop)

#ifdef __cplusplus
} // extern "C"
#endif

#endif // VCI_UDS_DEF_H
