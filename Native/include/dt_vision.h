#pragma once
#include <stdint.h>

#ifdef DT_VISION_EXPORTS
#define DT_API __declspec(dllexport)
#else
#define DT_API __declspec(dllimport)
#endif
#define DT_CALL __cdecl

#ifdef __cplusplus
extern "C"
{
#endif

/* 原生接口版本为一，使用六十四位架构和八字节对齐。
   成功返回零，无效参数返回一，处理或设备错误返回二，所有异常均在动态库内转换。
   错误说明属于当前线程，必须在下一次调用前复制；输入图像只读，输出句柄分别拥有释放责任。
   图像、相机及编码缓冲区必须分别调用匹配的释放入口，同一相机只在一个线程中顺序读取。 */
typedef void* dt_image;
typedef void* dt_camera;
typedef void* dt_yolo;

#pragma pack(push, 8)

typedef struct dt_settings
{
    int32_t struct_size;
    int32_t filter; /* 滤波编号：高斯、中值、双边、均值、无滤波，以及各微分算子。 */
    int32_t kernel_size;
    int32_t edge; /* 轮廓来源编号：灰度阈值、边缘检测，以及各一阶或二阶微分算子。 */
    int32_t derivative_kernel_size;
    int32_t edge_threshold;
    int32_t canny_low;
    int32_t canny_high;
    int32_t close_edge_gaps;
    int32_t edge_closing_size;
    int32_t segmentation; /* 分割编号：固定阈值、灰度区间、自动阈值。 */
    int32_t threshold;
    int32_t threshold_upper;
    int32_t invert;
    int32_t morphology; /* 形态学编号：开运算、闭运算、腐蚀、膨胀。 */
    int32_t reserved;
    double gaussian_sigma;
    double bilateral_sigma_color;
    double bilateral_sigma_space;
    double min_area;
    double match_score;
} dt_settings;

typedef struct dt_stats
{
    double total_area;
    double area;
    double perimeter;
    double score;
    double mean;
    double deviation;
    int64_t pixel_count;
    int32_t count;
    int32_t match_x;
    int32_t match_y;
    int32_t reserved;
} dt_stats;

#pragma pack(pop)

// 运行版本与错误报告接口。
/**
 * @brief 读取原生接口的版本号。
 * @note 用于调用前兼容性检查，接口布局发生不兼容变更时必须同步调整版本。
 * @return 当前原生接口版本号一。
 */
DT_API int32_t DT_CALL dt_abi_version(void);

/**
 * @brief 读取原生视觉库使用的图像库版本字符串。
 * @note 返回由原生库持有的静态字符串指针，调用方只读取，不得释放。
 * @return 由原生库持有的只读字符串，不得由调用方释放。
 */
DT_API const char* DT_CALL dt_opencv_version(void);

/**
 * @brief 取得最近一次原生调用的错误说明。
 * @note 字符串采用 UTF-8 编码保存且属于当前线程，需在下一次原生调用前复制内容，不得由调用方释放。
 * @return 由原生库持有的只读字符串，不得由调用方释放。
 */
DT_API const char* DT_CALL dt_last_error(void);

// 图像所有权、像素复制与编解码接口。
/**
 * @brief 从给定像素缓冲区复制创建原生图像。
 * @note 检查尺寸、通道、行跨度和缓冲区长度；成功输出的图像句柄须由配对释放函数销毁。
 * @param pixels 调用期间有效的像素缓冲区。
 * @param length 输入字节长度或输出编码长度，单位为字节。
 * @param width 请求或返回的图像宽度，单位为像素。
 * @param height 请求或返回的图像高度，单位为像素。
 * @param channels 图像通道数，支持一、三或四通道。
 * @param stride 每行像素占用的字节数；托管创建入口中零表示紧密排列。
 * @param output 接收新建图像或相机句柄的有效输出地址，失败时保持为空。
 * @return 零表示成功，一表示无效参数，二表示算法或设备运行错误。
 */
DT_API int32_t DT_CALL dt_image_create(
    const uint8_t* pixels,
    int32_t length,
    int32_t width,
    int32_t height,
    int32_t channels,
    int32_t stride,
    dt_image* output
);

/**
 * @brief 将编码字节解码为原生彩色图像。
 * @note 字节缓冲区在调用期间保持有效即可；成功图像由调用方接管，失败输出保持为空。
 * @param bytes 输入编码字节，或接收原生编码缓冲区的输出地址。
 * @param length 输入字节长度或输出编码长度，单位为字节。
 * @param output 接收新建图像或相机句柄的有效输出地址，失败时保持为空。
 * @return 零表示成功，一表示无效参数，二表示算法或设备运行错误。
 */
DT_API int32_t DT_CALL dt_image_decode(const uint8_t* bytes, int32_t length, dt_image* output);

/**
 * @brief 创建输入原生图像的独立副本。
 * @note 输入和输出互不共享可写像素，返回句柄需要独立释放。
 * @param source 输入原生图像；调用期间必须保持有效，函数不会修改其原始像素。
 * @param output 接收新建图像或相机句柄的有效输出地址，失败时保持为空。
 * @return 零表示成功，一表示无效参数，二表示算法或设备运行错误。
 */
DT_API int32_t DT_CALL dt_image_clone(dt_image source, dt_image* output);

/**
 * @brief 释放由原生图像入口分配的图像句柄。
 * @note 只允许释放仍有效且由该库创建的句柄，空句柄可安全传入；不得重复释放。
 * @param image 当前调用期间有效的原生图像句柄。
 * @return 无返回值。
 */
DT_API void DT_CALL dt_image_release(dt_image image);

DT_API int32_t
    DT_CALL
    /**
 * @brief 读取原生图像的宽度、高度和通道数。
 * @note 所有输出地址均须有效，函数只读取图像属性，不复制像素。
 * @param image 当前调用期间有效的原生图像句柄。
 * @param width 请求或返回的图像宽度，单位为像素。
 * @param height 请求或返回的图像高度，单位为像素。
 * @param channels 图像通道数，支持一、三或四通道。
 * @return 零表示成功，一表示无效参数，二表示算法或设备运行错误。
 */
    dt_image_info(dt_image image, int32_t* width, int32_t* height, int32_t* channels);

/**
 * @brief 将原生图像逐行复制到调用方缓冲区。
 * @note 目标容量必须覆盖紧密排列的全部像素，行尾填充不会复制到目标。
 * @param image 当前调用期间有效的原生图像句柄。
 * @param pixels 调用期间有效的像素缓冲区。
 * @param capacity 目标缓冲区可写容量，单位为字节。
 * @return 零表示成功，一表示无效参数，二表示算法或设备运行错误。
 */
DT_API int32_t DT_CALL dt_image_copy(dt_image image, uint8_t* pixels, int32_t capacity);

DT_API int32_t
    DT_CALL
    /**
 * @brief 按扩展名编码图像并分配输出字节缓冲区。
 * @note 成功后的字节缓冲区归调用方暂时持有，复制完毕必须使用配对缓冲区释放入口销毁。
 * @param image 当前调用期间有效的原生图像句柄。
 * @param extension 目标图像格式扩展名，例如无损图片格式扩展名。
 * @param bytes 输入编码字节，或接收原生编码缓冲区的输出地址。
 * @param length 输入字节长度或输出编码长度，单位为字节。
 * @return 零表示成功，一表示无效参数，二表示算法或设备运行错误。
 */
    dt_image_encode(dt_image image, const char* extension, uint8_t** bytes, int32_t* length);

/**
 * @brief 释放原生图像编码分配的字节缓冲区。
 * @note 与图像编码入口配对，不能用于释放托管数组、图像句柄或其他来源的地址。
 * @param bytes 输入编码字节，或接收原生编码缓冲区的输出地址。
 * @return 无返回值。
 */
DT_API void DT_CALL dt_buffer_release(uint8_t* bytes);

/* 操作零至七与托管枚举一致；八为直方图，九为分割，十为已滤波输入的掩膜生成。 */
/**
 * @brief 执行指定的原生图像处理操作并返回统计值。
 * @note 操作编号与托管枚举及扩展操作保持一致；模板仅在匹配操作中需要，返回图像单独拥有释放责任。
 * @param source 输入原生图像；调用期间必须保持有效，函数不会修改其原始像素。
 * @param operation 要执行的图像处理操作编号或枚举值。
 * @param settings 原生处理配方结构地址，所有字段须满足对应范围。
 * @param template_image 模板图像句柄，仅模板匹配需要有效值。
 * @param output 接收新建图像或相机句柄的有效输出地址，失败时保持为空。
 * @param stats 返回目标数量、几何特征或直方图统计的结构。
 * @return 零表示成功，一表示无效参数，二表示算法或设备运行错误。
 */
DT_API int32_t DT_CALL dt_process(
    dt_image source,
    int32_t operation,
    const dt_settings* settings,
    dt_image template_image,
    dt_image* output,
    dt_stats* stats
);

/**
 * @brief 执行统一的滤波、掩膜、轮廓测量和标注流程。
 * @note 输出标注图和二值图的地址必须互不相同；只有恰好一个有效轮廓时提供可用于建档的面积和周长。
 * @param source 输入原生图像；调用期间必须保持有效，函数不会修改其原始像素。
 * @param settings 原生处理配方结构地址，所有字段须满足对应范围。
 * @param annotated 接收带轮廓标注图像句柄的输出地址。
 * @param binary 接收单通道二值图像句柄的输出地址。
 * @param stats 返回目标数量、几何特征或直方图统计的结构。
 * @return 零表示成功，一表示无效参数，二表示算法或设备运行错误。
 */
DT_API int32_t DT_CALL dt_measure(
    dt_image source,
    const dt_settings* settings,
    dt_image* annotated,
    dt_image* binary,
    dt_stats* stats
);

/**
 * @brief 计算特征值相对于参考值的百分比误差。
 * @note 当前值须为有限非负数，参考值须为有限正数，非法数值与无效输出地址都返回参数错误。
 * @param current 当前测量的有限非负特征值。
 * @param reference 用于比较的有限正参考值。
 * @param error_percent 接收相对误差百分比的有效输出地址。
 * @return 零表示成功，一表示无效参数，二表示算法或设备运行错误。
 */
DT_API int32_t DT_CALL dt_relative_error(double current, double reference, double* error_percent);

/**
 * @brief 比较面积和周长是否同时落在独立容差范围内。
 * @note 返回两项百分比误差和匹配标志，使用包含边界的容差比较，失败不会被当作有效识别。
 * @param area 当前目标面积，单位为平方像素。
 * @param perimeter 当前目标闭合周长，单位为像素。
 * @param reference_area 参考产品面积，必须为有限正数，单位为平方像素。
 * @param reference_perimeter 参考产品周长，必须为有限正数，单位为像素。
 * @param area_tolerance 面积允许误差百分比，范围为零至一百。
 * @param perimeter_tolerance 周长允许误差百分比，范围为零至一百。
 * @param area_error 接收面积误差百分比的有效输出地址。
 * @param perimeter_error 接收周长误差百分比的有效输出地址。
 * @param matched 接收匹配标志的地址，非零表示面积和周长同时满足容差。
 * @return 零表示成功，一表示无效参数，二表示算法或设备运行错误。
 */
DT_API int32_t DT_CALL dt_match_features(
    double area,
    double perimeter,
    double reference_area,
    double reference_perimeter,
    double area_tolerance,
    double perimeter_tolerance,
    double* area_error,
    double* perimeter_error,
    int32_t* matched
);

/* 状态编号顺序：唯一识别、无匹配、多重匹配、目标无效、分辨率不符。 */
DT_API int32_t
    DT_CALL
    /**
 * @brief 将候选数量和场景有效性转换为识别状态编号。
 * @note 状态依次区分唯一匹配、无匹配、多个匹配、目标无效和分辨率不符，与托管识别枚举同步。
 * @param matches 候选匹配数量或候选匹配集合。
 * @param same_resolution 非零表示存在与当前图像分辨率一致的参考产品。
 * @param valid_target 非零表示测量得到了特征有效的单个目标。
 * @param status 接收识别状态编号的有效输出地址。
 * @return 零表示成功，一表示无效参数，二表示算法或设备运行错误。
 */
    dt_decide(int32_t matches, int32_t same_resolution, int32_t valid_target, int32_t* status);

// 相机创建、读取与释放接口。
DT_API int32_t
    DT_CALL
    /**
 * @brief 使用视频采集接口打开指定编号的相机。
 * @note 可请求图像分辨率；输出地址和编号先校验，失败时不向调用方转移相机资源。
 * @param index 设备枚举清单中的采集编号。
 * @param width 请求或返回的图像宽度，单位为像素。
 * @param height 请求或返回的图像高度，单位为像素。
 * @param output 接收新建图像或相机句柄的有效输出地址，失败时保持为空。
 * @return 零表示成功，一表示无效参数，二表示算法或设备运行错误。
 */
    dt_camera_open(int32_t index, int32_t width, int32_t height, dt_camera* output);

/**
 * @brief 从原生相机读取一幅独立图像。
 * @note 同一相机应在单一工作线程顺序使用；设备读取失败时返回错误且输出图像保持为空。
 * @param camera 已打开的原生相机句柄。
 * @param output 接收新建图像或相机句柄的有效输出地址，失败时保持为空。
 * @return 零表示成功，一表示无效参数，二表示算法或设备运行错误。
 */
DT_API int32_t DT_CALL dt_camera_read(dt_camera camera, dt_image* output);

/**
 * @brief 释放原生相机对象和底层采集资源。
 * @note 应在取帧工作结束后调用，只释放该库创建的句柄，空句柄可安全传入。
 * @param camera 已打开的原生相机句柄。
 * @return 无返回值。
 */
DT_API void DT_CALL dt_camera_release(dt_camera camera);

/**
 * @brief 从 ONNX 字节创建 CPU YOLO 会话；模型固定为 batch=1、方形 FP32 输入。
 * @param task 0 自动，1 检测，2 实例分割，3 姿态，4 旋转框，5 分类，6 语义分割。
 * @param labels_utf8 可选类别名，每行一类；空串采用 COCO 名称。
 * @note 成功句柄须调用 dt_yolo_release；同一会话只允许顺序调用。
 */
DT_API int32_t DT_CALL dt_yolo_create(
    const uint8_t* model,
    int32_t length,
    int32_t input_size,
    int32_t task,
    double confidence,
    double iou,
    const char* labels_utf8,
    dt_yolo* output
);

/**
 * @brief 推理并返回标注图和 UTF-8 JSON；失败时输出清空。
 * @note 标注图使用 dt_image_release，JSON 使用 dt_buffer_release；不修改源图。
 */
DT_API int32_t DT_CALL dt_yolo_predict(
    dt_yolo session,
    dt_image source,
    dt_image* annotated,
    uint8_t** json,
    int32_t* length
);

/** @brief 释放 YOLO 会话；空句柄可安全传入，不得与推理并发释放。 */
DT_API void DT_CALL dt_yolo_release(dt_yolo session);

#ifdef __cplusplus
}
#endif
