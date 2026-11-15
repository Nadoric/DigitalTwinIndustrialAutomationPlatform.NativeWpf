#include "dt_vision.h"
#include "inference.h"
#include "yolo_draw.hpp"

#include <opencv2/core.hpp>
#include <opencv2/imgproc.hpp>
#include <opencv2/geometry.hpp>
#include <opencv2/imgcodecs.hpp>
#include <opencv2/videoio.hpp>

#include <algorithm>
#include <cmath>
#include <cstring>
#include <limits>
#include <memory>
#include <iomanip>
#include <locale>
#include <sstream>
#include <stdexcept>
#include <string>
#include <vector>

static_assert(sizeof(dt_settings) == 104, "Settings ABI changed");
static_assert(sizeof(dt_stats) == 72, "Stats ABI changed");
static_assert(
    CV_VERSION_MAJOR == 5 && CV_VERSION_MINOR == 0 && CV_VERSION_REVISION == 0,
    "This project requires the specified OpenCV 5.0.0 distribution"
);

namespace
{
    thread_local std::string error_text;

    /**
     * @brief 验证不涉及指针生命周期的算法参数条件。
     * @note 条件不满足时抛出参数异常，由最外层错误边界转换为状态码；指针入口使用显式判断供静态分析识别。
     * @param condition 需要成立的算法参数条件。
     * @param message 条件失败时写入参数异常的说明。
     * @return 无返回值。
     */
    void require(bool condition, const char* message)
    {
        if (!condition)
        {
            throw std::invalid_argument(message);
        }
    }

    /**
     * @brief 为一次原生接口调用建立统一的异常边界。
     * @note 调用前清除线程局部错误说明，区分参数异常、处理异常和未知异常，避免异常跨越托管调用边界。
     * @param action 在当前线程执行的原生处理回调。
     * @return 零表示成功，一表示无效参数，二表示处理或设备运行错误。
     */
    template <class F>
    int32_t guarded(F&& action) noexcept
    {
        try
        {
            error_text.clear();
            action();
            return 0;
        }
        catch (const std::invalid_argument& e)
        {
            error_text = e.what();
            return 1;
        }
        catch (const std::exception& e)
        {
            error_text = e.what();
            return 2;
        }
        catch (...)
        {
            error_text = "Unknown native error";
            return 2;
        }
    }

    /**
     * @brief 校验不透明图像句柄并取得只读图像引用。
     * @note 检查句柄非空、图像非空、八位深度及支持的通道数；引用只在原句柄保持有效期间使用。
     * @param handle 当前调用期间保持有效的原生图像句柄。
     * @return 与输入句柄对应的只读图像引用，不转移释放责任。
     */
    const cv::Mat& image_of(dt_image handle)
    {
        if (!(handle != nullptr))
        {
            throw std::invalid_argument("Image handle is null");
        }
        const auto& image = *static_cast<const cv::Mat*>(handle);
        require(
            !image.empty() && image.depth() == CV_8U
                && (image.channels() == 1 || image.channels() == 3 || image.channels() == 4),
            "Expected a nonempty 8-bit Gray/BGR/BGRA image"
        );
        return image;
    }

    /**
     * @brief 验证原生设置结构的布局、枚举值和参数范围。
     * @note 先显式检查指针和结构大小，再检查核尺寸、阈值、有限数和布尔取值，阻止无效设置进入图像运算。
     * @param s 图像处理配方结构，使用前需验证指针、结构大小和字段范围。
     * @return 无返回值；无效参数通过异常交给外层错误边界处理。
     */
    void validate(const dt_settings* s)
    {
        if (!(s && s->struct_size == sizeof(dt_settings)))
        {
            throw std::invalid_argument("Incompatible settings ABI");
        }
        require(
            s->filter >= 0 && s->filter <= 10 && s->edge >= 0 && s->edge <= 7
                && s->segmentation >= 0 && s->segmentation <= 2 && s->morphology >= 0
                && s->morphology <= 3,
            "Invalid algorithm selection"
        );
        require(
            s->kernel_size >= 3 && s->kernel_size <= 31 && s->kernel_size % 2 == 1
                && (s->derivative_kernel_size == 3 || s->derivative_kernel_size == 5
                    || s->derivative_kernel_size == 7)
                && s->edge_closing_size >= 3 && s->edge_closing_size <= 15
                && s->edge_closing_size % 2 == 1,
            "Invalid kernel size"
        );
        require(
            s->threshold >= 0 && s->threshold <= 255 && s->threshold_upper >= 0
                && s->threshold_upper <= 255
                && (s->segmentation != 1 || s->threshold <= s->threshold_upper)
                && s->edge_threshold >= 0 && s->edge_threshold <= 255 && s->canny_low >= 0
                && s->canny_high <= 255 && s->canny_low < s->canny_high,
            "Invalid thresholds"
        );
        require(
            std::isfinite(s->gaussian_sigma) && s->gaussian_sigma >= 0 && s->gaussian_sigma <= 100
                && std::isfinite(s->bilateral_sigma_color) && s->bilateral_sigma_color > 0
                && s->bilateral_sigma_color <= 1000 && std::isfinite(s->bilateral_sigma_space)
                && s->bilateral_sigma_space > 0 && s->bilateral_sigma_space <= 1000
                && std::isfinite(s->min_area) && s->min_area >= 0 && std::isfinite(s->match_score)
                && s->match_score >= 0 && s->match_score <= 1,
            "Invalid sigma, area or match score"
        );
        require(
            (s->invert == 0 || s->invert == 1)
                && (s->close_edge_gaps == 0 || s->close_edge_gaps == 1),
            "Boolean fields must be 0 or 1"
        );
    }

    /**
     * @brief 生成输入图像的独立灰度副本。
     * @note 彩色图像依据三或四通道选择转换方式，已经是灰度图时仍克隆，避免后续步骤修改输入。
     * @param source 输入原生图像；调用期间必须保持有效，函数不会修改其原始像素。
     * @return 八位单通道灰度图像，由返回对象自动管理内存。
     */
    cv::Mat gray_of(const cv::Mat& source)
    {
        if (source.channels() == 1)
        {
            return source.clone();
        }
        cv::Mat gray;
        cv::cvtColor(
            source, gray, source.channels() == 4 ? cv::COLOR_BGRA2GRAY : cv::COLOR_BGR2GRAY
        );
        return gray;
    }

    /**
     * @brief 把灰度或四通道输入转换为适合绘制彩色标注的三通道图。
     * @note 输入已为三通道时返回克隆，所有分支都保持输入图像不变。
     * @param source 输入原生图像；调用期间必须保持有效，函数不会修改其原始像素。
     * @return 用于显示和标注的独立三通道图像。
     */
    cv::Mat bgr_of(const cv::Mat& source)
    {
        cv::Mat bgr;
        if (source.channels() == 1)
        {
            cv::cvtColor(source, bgr, cv::COLOR_GRAY2BGR);
        }
        else if (source.channels() == 4)
        {
            cv::cvtColor(source, bgr, cv::COLOR_BGRA2BGR);
        }
        else
        {
            bgr = source.clone();
        }
        return bgr;
    }

    /**
     * @brief 按所选微分算子计算灰度图的梯度幅值或二阶响应。
     * @note 一阶导数先保留浮点符号再求幅值，二阶响应最后取绝对值；不执行逐图归一化，以保持阈值含义一致。
     * @param source 输入原生图像；调用期间必须保持有效，函数不会修改其原始像素。
     * @param kind 微分算子编号，与处理配方中的边缘算子顺序对应。
     * @param s 图像处理配方结构，使用前需验证指针、结构大小和字段范围。
     * @return 八位灰度响应图像。
     */
    cv::Mat derivative(const cv::Mat& source, int kind, const dt_settings& s)
    {
        const auto gray = gray_of(source);
        cv::Mat x;
        cv::Mat y;
        cv::Mat magnitude;
        cv::Mat result;
        switch (kind)
        {
            case 2:
                cv::Sobel(gray, x, CV_32F, 1, 0, s.derivative_kernel_size);
                cv::Sobel(gray, y, CV_32F, 0, 1, s.derivative_kernel_size);
                break;

            case 3:
                cv::Scharr(gray, x, CV_32F, 1, 0);
                cv::Scharr(gray, y, CV_32F, 0, 1);
                break;

            case 4:
            {
                const cv::Mat kx = cv::Mat_<float>({3, 3}, {-1, 0, 1, -1, 0, 1, -1, 0, 1});
                const cv::Mat ky = cv::Mat_<float>({3, 3}, {-1, -1, -1, 0, 0, 0, 1, 1, 1});
                cv::filter2D(gray, x, CV_32F, kx);
                cv::filter2D(gray, y, CV_32F, ky);
                break;
            }
            case 5:
            {
                const cv::Mat kx = cv::Mat_<float>({2, 2}, {1, 0, 0, -1});
                const cv::Mat ky = cv::Mat_<float>({2, 2}, {0, 1, -1, 0});
                cv::filter2D(gray, x, CV_32F, kx);
                cv::filter2D(gray, y, CV_32F, ky);
                break;
            }
            case 6:
                cv::Laplacian(gray, x, CV_32F, s.derivative_kernel_size);
                cv::convertScaleAbs(x, result);
                return result;

            case 7:
            {
                cv::Mat blurred;
                cv::GaussianBlur(
                    gray, blurred, cv::Size(s.kernel_size, s.kernel_size), s.gaussian_sigma
                );
                cv::Laplacian(blurred, x, CV_32F, s.derivative_kernel_size);
                cv::convertScaleAbs(x, result);
                return result;
            }
            default:
                throw std::invalid_argument("Unknown derivative");
        }
        // 在浮点域保留导数符号，最后再取梯度幅值或绝对值；不按单幅图像的最大值归一化。
        cv::magnitude(x, y, magnitude);
        cv::convertScaleAbs(magnitude, result);
        return result;
    }

    /**
     * @brief 按配方执行灰度优先滤波。
     * @note 统一先灰度化，再选择平滑、保边或微分滤波；无滤波分支也返回独立的灰度图像。
     * @param source 输入原生图像；调用期间必须保持有效，函数不会修改其原始像素。
     * @param s 图像处理配方结构，使用前需验证指针、结构大小和字段范围。
     * @return 滤波后的八位单通道图像。
     */
    cv::Mat filter(const cv::Mat& source, const dt_settings& s)
    {
        const auto gray = gray_of(
            source
        ); // 先灰度化再滤波；非线性滤波尤其需要保持这一顺序，才能让建档与识别特征一致。
        if (s.filter == 4)
        {
            return gray;
        }
        if (s.filter >= 5)
        {
            return derivative(gray, s.filter - 5 + 2, s);
        }
        cv::Mat output;
        const cv::Size size(s.kernel_size, s.kernel_size);
        switch (s.filter)
        {
            case 0:
                cv::GaussianBlur(gray, output, size, s.gaussian_sigma);
                break;

            case 1:
                cv::medianBlur(gray, output, s.kernel_size);
                break;

            case 2:
                cv::bilateralFilter(
                    gray, output, s.kernel_size, s.bilateral_sigma_color, s.bilateral_sigma_space
                );
                break;

            case 3:
                cv::blur(gray, output, size);
                break;
        }
        return output;
    }

    /**
     * @brief 按固定阈值、灰度区间或自动阈值生成前景掩膜。
     * @note 区间分割包含上下边界；前景反选在相同分割结果上执行，保持建档和识别的配方行为一致。
     * @param source 输入原生图像；调用期间必须保持有效，函数不会修改其原始像素。
     * @param s 图像处理配方结构，使用前需验证指针、结构大小和字段范围。
     * @return 像素仅包含零和最大灰度值的二值图像。
     */
    cv::Mat segment(const cv::Mat& source, const dt_settings& s)
    {
        const auto gray = gray_of(source);
        cv::Mat binary;
        if (s.segmentation == 1)
        {
            cv::inRange(gray, cv::Scalar(s.threshold), cv::Scalar(s.threshold_upper), binary);
            if (s.invert)
            {
                cv::bitwise_not(binary, binary);
            }
        }
        else
        {
            cv::threshold(
                gray,
                binary,
                s.segmentation == 2 ? 0 : s.threshold,
                255,
                (s.invert ? cv::THRESH_BINARY_INV : cv::THRESH_BINARY)
                    | (s.segmentation == 2 ? cv::THRESH_OTSU : 0)
            );
        }
        return binary;
    }

    /**
     * @brief 从已滤波图像生成可用于提取轮廓的二值掩膜。
     * @note 根据配方选择阈值、边缘或梯度阈值；需要时执行闭运算连接断点，本函数不会重复执行输入滤波。
     * @param filtered 已经完成灰度与滤波的原生图像。
     * @param s 图像处理配方结构，使用前需验证指针、结构大小和字段范围。
     * @return 与输入尺寸相同的单通道二值图像。
     */
    cv::Mat mask(const cv::Mat& filtered, const dt_settings& s)
    {
        cv::Mat result;
        if (s.edge == 0)
        {
            result = segment(filtered, s);
        }
        else if (s.edge == 1)
        {
            cv::Canny(
                gray_of(filtered), result, s.canny_low, s.canny_high, s.derivative_kernel_size, true
            );
        }
        else
        {
            cv::threshold(
                derivative(filtered, s.edge, s), result, s.edge_threshold, 255, cv::THRESH_BINARY
            );
        }
        if (s.edge != 0 && s.close_edge_gaps)
        {
            const auto kernel = cv::getStructuringElement(
                cv::MORPH_RECT, cv::Size(s.edge_closing_size, s.edge_closing_size)
            );
            cv::morphologyEx(result, result, cv::MORPH_CLOSE, kernel);
        }
        return result;
    }

    using Contours = std::vector<std::vector<cv::Point>>;

    /**
     * @brief 提取外部轮廓并按最小面积过滤。
     * @note 采用简化轮廓点表示，仅保留绝对面积达到配方要求的轮廓，剔除小面积噪声。
     * @param binary 接收单通道二值图像句柄的输出地址。
     * @param min_area 允许保留的最小轮廓面积，单位为平方像素。
     * @return 过滤后的独立轮廓点集合。
     */
    Contours contours_of(const cv::Mat& binary, double min_area)
    {
        Contours contours;
        cv::findContours(binary, contours, cv::RETR_EXTERNAL, cv::CHAIN_APPROX_SIMPLE);
        contours.erase(
            std::remove_if(
                contours.begin(),
                contours.end(),
                [=](const auto& c)
                {
                    return std::abs(cv::contourArea(c)) < min_area;
                }
            ),
            contours.end()
        );
        return contours;
    }

    /**
     * @brief 统计灰度直方图并生成可直接显示的绘图结果。
     * @note 同时填写像素数、均值与标准差；柱形高度只按本次直方图峰值缩放，不影响实际图像处理阈值。
     * @param source 输入原生图像；调用期间必须保持有效，函数不会修改其原始像素。
     * @param stats 返回目标数量、几何特征或直方图统计的结构。
     * @return 白色背景的三通道直方图图像。
     */
    cv::Mat histogram(const cv::Mat& source, dt_stats& stats)
    {
        const auto gray = gray_of(source);
        cv::Mat hist;
        int channels[] = {0};
        int sizes[] = {256};
        float range[] = {0, 256};
        const float* ranges[] = {range};
        cv::calcHist(&gray, 1, channels, cv::Mat(), hist, 1, sizes, ranges);
        double maximum = 0;
        cv::minMaxLoc(hist, nullptr, &maximum);
        cv::Scalar mean;
        cv::Scalar deviation;
        cv::meanStdDev(gray, mean, deviation);
        stats.mean = mean[0];
        stats.deviation = deviation[0];
        stats.pixel_count = static_cast<int64_t>(gray.total());
        cv::Mat plot(420, 820, CV_8UC3, cv::Scalar::all(255));
        for (int i = 0; i < 256; ++i)
        {
            const int height =
                maximum <= 0 ? 0 : static_cast<int>(hist.at<float>(i) / maximum * 310);
            cv::rectangle(
                plot,
                cv::Point(30 + i * 3, 350 - height),
                cv::Point(32 + i * 3, 350),
                cv::Scalar(200, 110, 30),
                -1
            );
        }
        cv::line(plot, cv::Point(30, 350), cv::Point(800, 350), cv::Scalar::all(0));
        cv::putText(
            plot,
            "0                      Grayscale intensity                      255",
            cv::Point(28, 380),
            cv::FONT_HERSHEY_SIMPLEX,
            .55,
            cv::Scalar::all(0)
        );
        return plot;
    }

    /**
     * @brief 根据操作编号执行图像工具流程并填写统计结果。
     * @note 支持原图、灰度、滤波、分割、轮廓、检测、形态学、模板匹配和直方图；匹配前校验模板尺寸与纹理。
     * @param source 输入原生图像；调用期间必须保持有效，函数不会修改其原始像素。
     * @param op 图像工具操作编号，与托管图像操作枚举和扩展编号一致。
     * @param s 图像处理配方结构，使用前需验证指针、结构大小和字段范围。
     * @param templ 仅在模板匹配操作中使用的图像句柄，其他操作可为空。
     * @param stats 返回目标数量、几何特征或直方图统计的结构。
     * @return 由外层接口接管并返回给调用方的处理图像。
     */
    cv::Mat process(
        const cv::Mat& source, int op, const dt_settings& s, dt_image templ, dt_stats& stats
    )
    {
        if (op == 0)
        {
            return source.clone();
        }

        if (op == 1)
        {
            return filter(source, s);
        }

        if (op == 2)
        {
            return mask(filter(source, s), s);
        }

        if (op == 7)
        {
            return gray_of(source);
        }

        if (op == 8)
        {
            return histogram(source, stats);
        }

        if (op == 9)
        {
            return segment(source, s);
        }

        if (op == 10)
        {
            return mask(source, s);
        }

        if (op == 5)
        {
            cv::Mat result;
            const int operations[] = {
                cv::MORPH_OPEN, cv::MORPH_CLOSE, cv::MORPH_ERODE, cv::MORPH_DILATE
            };
            cv::morphologyEx(
                segment(source, s),
                result,
                operations[s.morphology],
                cv::getStructuringElement(cv::MORPH_RECT, cv::Size(s.kernel_size, s.kernel_size))
            );
            return result;
        }

        if (op == 3 || op == 4)
        {
            const auto filtered = filter(source, s);
            const auto contours = contours_of(mask(filtered, s), s.min_area);
            auto output = bgr_of(filtered);
            for (const auto& contour : contours)
            {
                const double area = std::abs(cv::contourArea(contour));
                ++stats.count;
                stats.total_area += area;
                const auto rect = cv::boundingRect(contour);
                cv::drawContours(output, Contours{contour}, -1, cv::Scalar(0, 170, 255), 2);
                if (op == 4)
                {
                    cv::rectangle(output, rect, cv::Scalar(0, 190, 0), 2);
                    cv::putText(
                        output,
                        cv::format("#%d A:%.0fpx2", stats.count, area),
                        cv::Point(rect.x, std::max(18, rect.y - 8)),
                        cv::FONT_HERSHEY_SIMPLEX,
                        .55,
                        cv::Scalar(0, 120, 0),
                        2
                    );
                }
            }
            return output;
        }

        if (op == 6)
        {
            const auto& template_image = image_of(templ);
            require(
                template_image.cols <= source.cols && template_image.rows <= source.rows,
                "Template dimensions exceed source image"
            );
            const auto template_gray = gray_of(template_image);
            cv::Scalar mean;
            cv::Scalar deviation;
            cv::meanStdDev(template_gray, mean, deviation);
            require(deviation[0] >= .001, "Template is constant; select a textured template");
            cv::Mat scores;
            cv::matchTemplate(gray_of(source), template_gray, scores, cv::TM_CCOEFF_NORMED);
            cv::Point location;
            cv::minMaxLoc(scores, nullptr, &stats.score, nullptr, &location);
            const bool matched = stats.score >= s.match_score;
            stats.match_x = location.x;
            stats.match_y = location.y;
            stats.count = matched ? 1 : 0;
            auto output = bgr_of(source);
            const auto color = matched ? cv::Scalar(0, 190, 0) : cv::Scalar(0, 0, 230);
            cv::rectangle(output, cv::Rect(location, template_image.size()), color, 2);
            cv::putText(
                output,
                cv::format("%s %.3f", matched ? "MATCH" : "NO MATCH", stats.score),
                cv::Point(location.x, std::max(20, location.y - 10)),
                cv::FONT_HERSHEY_SIMPLEX,
                .65,
                color,
                2
            );
            return output;
        }
        throw std::invalid_argument("Unknown image operation");
    }

    /**
     * @brief 计算有限非负测量值相对于有限正参考值的百分比误差。
     * @note 计算后再次确认结果为有限数，避免异常参考值或数值溢出进入容差比较。
     * @param current 当前测量的有限非负特征值。
     * @param reference 用于比较的有限正参考值。
     * @return 以百分比表示的绝对相对误差。
     */
    double relative_error(double current, double reference)
    {
        require(
            std::isfinite(current) && current >= 0 && std::isfinite(reference) && reference > 0,
            "Invalid feature value or nonpositive reference"
        );
        const double result = std::abs(current - reference) / reference * 100;
        require(std::isfinite(result), "Relative feature error overflow");
        return result;
    }
} // 匿名命名空间结束，内部辅助函数不导出到动态库接口。

/**
 * @brief 读取原生接口的版本号。
 * @note 用于调用前兼容性检查，接口布局发生不兼容变更时必须同步调整版本。
 * @return 当前原生接口版本号一。
 */
int32_t DT_CALL dt_abi_version()
{
    return 1;
}

/**
 * @brief 读取原生视觉库使用的图像库版本字符串。
 * @note 返回由原生库持有的静态字符串指针，调用方只读取，不得释放。
 * @return 由原生库持有的只读字符串，不得由调用方释放。
 */
const char* DT_CALL dt_opencv_version()
{
    return CV_VERSION;
}

/**
 * @brief 取得最近一次原生调用的错误说明。
 * @note 字符串采用 UTF-8 编码保存且属于当前线程，需在下一次原生调用前复制内容，不得由调用方释放。
 * @return 由原生库持有的只读字符串，不得由调用方释放。
 */
const char* DT_CALL dt_last_error()
{
    return error_text.c_str();
}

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
int32_t DT_CALL dt_image_create(
    const uint8_t* pixels,
    int32_t length,
    int32_t width,
    int32_t height,
    int32_t channels,
    int32_t stride,
    dt_image* output
)
{
    if (output)
    {
        *output = nullptr;
    }
    return guarded(
        [&]
        {
            if (!(output && pixels && width > 0 && height > 0
                  && (channels == 1 || channels == 3 || channels == 4)))
            {
                throw std::invalid_argument("Invalid pixel buffer dimensions");
            }
            if (!(static_cast<int64_t>(stride) >= static_cast<int64_t>(width) * channels
                  && static_cast<int64_t>(length) >= static_cast<int64_t>(stride) * height))
            {
                throw std::invalid_argument("Pixel buffer is too small");
            }
            const cv::Mat view(
                height, width, CV_MAKETYPE(CV_8U, channels), const_cast<uint8_t*>(pixels), stride
            );
            *output = new cv::Mat(view.clone());
        }
    );
}

/**
 * @brief 将编码字节解码为原生彩色图像。
 * @note 字节缓冲区在调用期间保持有效即可；成功图像由调用方接管，失败输出保持为空。
 * @param bytes 输入编码字节，或接收原生编码缓冲区的输出地址。
 * @param length 输入字节长度或输出编码长度，单位为字节。
 * @param output 接收新建图像或相机句柄的有效输出地址，失败时保持为空。
 * @return 零表示成功，一表示无效参数，二表示算法或设备运行错误。
 */
int32_t DT_CALL dt_image_decode(const uint8_t* bytes, int32_t length, dt_image* output)
{
    if (output)
    {
        *output = nullptr;
    }
    return guarded(
        [&]
        {
            if (!(output && bytes && length > 0))
            {
                throw std::invalid_argument("Encoded image buffer is empty");
            }
            auto image = std::make_unique<cv::Mat>(cv::imdecode(
                cv::Mat(1, length, CV_8U, const_cast<uint8_t*>(bytes)), cv::IMREAD_COLOR
            ));
            require(!image->empty(), "Cannot decode image bytes");
            *output = image.release();
        }
    );
}

/**
 * @brief 创建输入原生图像的独立副本。
 * @note 输入和输出互不共享可写像素，返回句柄需要独立释放。
 * @param source 输入原生图像；调用期间必须保持有效，函数不会修改其原始像素。
 * @param output 接收新建图像或相机句柄的有效输出地址，失败时保持为空。
 * @return 零表示成功，一表示无效参数，二表示算法或设备运行错误。
 */
int32_t DT_CALL dt_image_clone(dt_image source, dt_image* output)
{
    if (output)
    {
        *output = nullptr;
    }
    return guarded(
        [&]
        {
            if (!(output))
            {
                throw std::invalid_argument("Output is null");
            }
            *output = new cv::Mat(image_of(source).clone());
        }
    );
}

/**
 * @brief 释放由原生图像入口分配的图像句柄。
 * @note 只允许释放仍有效且由该库创建的句柄，空句柄可安全传入；不得重复释放。
 * @param image 当前调用期间有效的原生图像句柄。
 * @return 无返回值。
 */
void DT_CALL dt_image_release(dt_image image)
{
    delete static_cast<cv::Mat*>(image);
}

/**
 * @brief 读取原生图像的宽度、高度和通道数。
 * @note 所有输出地址均须有效，函数只读取图像属性，不复制像素。
 * @param image 当前调用期间有效的原生图像句柄。
 * @param width 请求或返回的图像宽度，单位为像素。
 * @param height 请求或返回的图像高度，单位为像素。
 * @param channels 图像通道数，支持一、三或四通道。
 * @return 零表示成功，一表示无效参数，二表示算法或设备运行错误。
 */
int32_t DT_CALL dt_image_info(dt_image image, int32_t* width, int32_t* height, int32_t* channels)
{
    return guarded(
        [&]
        {
            if (!(width && height && channels))
            {
                throw std::invalid_argument("Output is null");
            }
            const auto& source = image_of(image);
            *width = source.cols;
            *height = source.rows;
            *channels = source.channels();
        }
    );
}

/**
 * @brief 将原生图像逐行复制到调用方缓冲区。
 * @note 目标容量必须覆盖紧密排列的全部像素，行尾填充不会复制到目标。
 * @param image 当前调用期间有效的原生图像句柄。
 * @param pixels 调用期间有效的像素缓冲区。
 * @param capacity 目标缓冲区可写容量，单位为字节。
 * @return 零表示成功，一表示无效参数，二表示算法或设备运行错误。
 */
int32_t DT_CALL dt_image_copy(dt_image image, uint8_t* pixels, int32_t capacity)
{
    return guarded(
        [&]
        {
            const auto& source = image_of(image);
            const auto row_bytes = static_cast<size_t>(source.cols) * source.elemSize();
            if (!(pixels && capacity >= 0
                  && static_cast<uint64_t>(capacity) >= row_bytes * source.rows))
            {
                throw std::invalid_argument("Output pixel buffer is too small");
            }
            for (int row = 0; row < source.rows; ++row)
            {
                std::memcpy(pixels + row * row_bytes, source.ptr(row), row_bytes);
            }
        }
    );
}

/**
 * @brief 按扩展名编码图像并分配输出字节缓冲区。
 * @note 成功后的字节缓冲区归调用方暂时持有，复制完毕必须使用配对缓冲区释放入口销毁。
 * @param image 当前调用期间有效的原生图像句柄。
 * @param extension 目标图像格式扩展名，例如无损图片格式扩展名。
 * @param bytes 输入编码字节，或接收原生编码缓冲区的输出地址。
 * @param length 输入字节长度或输出编码长度，单位为字节。
 * @return 零表示成功，一表示无效参数，二表示算法或设备运行错误。
 */
int32_t DT_CALL
dt_image_encode(dt_image image, const char* extension, uint8_t** bytes, int32_t* length)
{
    if (bytes)
    {
        *bytes = nullptr;
    }
    if (length)
    {
        *length = 0;
    }
    return guarded(
        [&]
        {
            if (!(extension && bytes && length))
            {
                throw std::invalid_argument("Output or extension is null");
            }
            std::vector<uint8_t> encoded;
            if (!(cv::imencode(extension, image_of(image), encoded)))
            {
                throw std::invalid_argument("Image encoding failed");
            }
            require(
                encoded.size() <= static_cast<size_t>(std::numeric_limits<int32_t>::max()),
                "Encoded image too large"
            );
            auto result = std::make_unique<uint8_t[]>(encoded.size());
            std::memcpy(result.get(), encoded.data(), encoded.size());
            *length = static_cast<int32_t>(encoded.size());
            *bytes = result.release();
        }
    );
}

/**
 * @brief 释放原生图像编码分配的字节缓冲区。
 * @note 与图像编码入口配对，不能用于释放托管数组、图像句柄或其他来源的地址。
 * @param bytes 输入编码字节，或接收原生编码缓冲区的输出地址。
 * @return 无返回值。
 */
void DT_CALL dt_buffer_release(uint8_t* bytes)
{
    delete[] bytes;
}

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
int32_t DT_CALL dt_process(
    dt_image source,
    int32_t operation,
    const dt_settings* settings,
    dt_image template_image,
    dt_image* output,
    dt_stats* stats
)
{
    if (output)
    {
        *output = nullptr;
    }
    if (stats)
    {
        *stats = {};
    }
    return guarded(
        [&]
        {
            if (!(output && stats))
            {
                throw std::invalid_argument("Output is null");
            }
            validate(settings);
            auto result = std::make_unique<cv::Mat>(
                process(image_of(source), operation, *settings, template_image, *stats)
            );
            *output = result.release();
        }
    );
}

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
int32_t DT_CALL dt_measure(
    dt_image source,
    const dt_settings* settings,
    dt_image* annotated,
    dt_image* binary,
    dt_stats* stats
)
{
    if (annotated)
    {
        *annotated = nullptr;
    }
    if (binary)
    {
        *binary = nullptr;
    }
    if (stats)
    {
        *stats = {};
    }
    return guarded(
        [&]
        {
            if (!(annotated && binary && annotated != binary && stats))
            {
                throw std::invalid_argument("Invalid measurement outputs");
            }
            validate(settings);
            const auto filtered = filter(image_of(source), *settings);
            auto mask_image = std::make_unique<cv::Mat>(mask(filtered, *settings));
            const auto contours = contours_of(*mask_image, settings->min_area);
            auto display = std::make_unique<cv::Mat>(bgr_of(filtered));
            stats->count = static_cast<int32_t>(contours.size());
            if (!contours.empty())
            {
                cv::drawContours(*display, contours, -1, cv::Scalar(0, 180, 0), 2);
            }
            if (contours.size() == 1)
            {
                stats->area = std::abs(cv::contourArea(contours[0]));
                stats->perimeter = cv::arcLength(contours[0], true);
                cv::putText(
                    *display,
                    cv::format("A=%.1fpx2  P=%.1fpx", stats->area, stats->perimeter),
                    cv::Point(12, 28),
                    cv::FONT_HERSHEY_SIMPLEX,
                    .65,
                    cv::Scalar(0, 130, 0),
                    2
                );
            }
            *annotated = display.release();
            *binary = mask_image.release();
        }
    );
}

/**
 * @brief 计算特征值相对于参考值的百分比误差。
 * @note 当前值须为有限非负数，参考值须为有限正数，非法数值与无效输出地址都返回参数错误。
 * @param current 当前测量的有限非负特征值。
 * @param reference 用于比较的有限正参考值。
 * @param error_percent 接收相对误差百分比的有效输出地址。
 * @return 零表示成功，一表示无效参数，二表示算法或设备运行错误。
 */
int32_t DT_CALL dt_relative_error(double current, double reference, double* error_percent)
{
    return guarded(
        [&]
        {
            if (!(error_percent))
            {
                throw std::invalid_argument("Output is null");
            }
            *error_percent = relative_error(current, reference);
        }
    );
}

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
int32_t DT_CALL dt_match_features(
    double area,
    double perimeter,
    double reference_area,
    double reference_perimeter,
    double area_tolerance,
    double perimeter_tolerance,
    double* area_error,
    double* perimeter_error,
    int32_t* matched
)
{
    return guarded(
        [&]
        {
            if (!(area_error && perimeter_error && matched))
            {
                throw std::invalid_argument("Output is null");
            }
            require(
                std::isfinite(area_tolerance) && area_tolerance >= 0 && area_tolerance <= 100
                    && std::isfinite(perimeter_tolerance) && perimeter_tolerance >= 0
                    && perimeter_tolerance <= 100,
                "Invalid feature tolerance"
            );
            *area_error = relative_error(area, reference_area);
            *perimeter_error = relative_error(perimeter, reference_perimeter);
            *matched = (*area_error <= area_tolerance + 1e-9
                        && *perimeter_error <= perimeter_tolerance + 1e-9)
                           ? 1
                           : 0;
        }
    );
}

/**
 * @brief 将候选数量和场景有效性转换为识别状态编号。
 * @note 状态依次区分唯一匹配、无匹配、多个匹配、目标无效和分辨率不符，与托管识别枚举同步。
 * @param matches 候选匹配数量或候选匹配集合。
 * @param same_resolution 非零表示存在与当前图像分辨率一致的参考产品。
 * @param valid_target 非零表示测量得到了特征有效的单个目标。
 * @param status 接收识别状态编号的有效输出地址。
 * @return 零表示成功，一表示无效参数，二表示算法或设备运行错误。
 */
int32_t DT_CALL
dt_decide(int32_t matches, int32_t same_resolution, int32_t valid_target, int32_t* status)
{
    return guarded(
        [&]
        {
            if (!(status && matches >= 0))
            {
                throw std::invalid_argument("Invalid match count or output");
            }

            if (matches == 1)
            {
                *status = 0;
            }
            else if (matches > 1)
            {
                *status = 2;
            }
            else if (!same_resolution)
            {
                *status = 4;
            }
            else if (!valid_target)
            {
                *status = 3;
            }
            else
            {
                *status = 1;
            }
        }
    );
}

/**
 * @brief 使用视频采集接口打开指定编号的相机。
 * @note 可请求图像分辨率；输出地址和编号先校验，失败时不向调用方转移相机资源。
 * @param index 设备枚举清单中的采集编号。
 * @param width 请求或返回的图像宽度，单位为像素。
 * @param height 请求或返回的图像高度，单位为像素。
 * @param output 接收新建图像或相机句柄的有效输出地址，失败时保持为空。
 * @return 零表示成功，一表示无效参数，二表示算法或设备运行错误。
 */
int32_t DT_CALL dt_camera_open(int32_t index, int32_t width, int32_t height, dt_camera* output)
{
    if (output)
    {
        *output = nullptr;
    }
    return guarded(
        [&]
        {
            if (!(output && index >= 0 && width >= 0 && height >= 0))
            {
                throw std::invalid_argument("Invalid camera index or dimensions");
            }
            auto camera = std::make_unique<cv::VideoCapture>(index, cv::CAP_DSHOW);
            if (!camera->isOpened())
            {
                throw std::runtime_error(
                    "Cannot open DirectShow camera; check driver, privacy "
                    "settings and device usage"
                );
            }
            if (width > 0)
            {
                camera->set(cv::CAP_PROP_FRAME_WIDTH, width);
            }
            if (height > 0)
            {
                camera->set(cv::CAP_PROP_FRAME_HEIGHT, height);
            }
            camera->set(cv::CAP_PROP_BUFFERSIZE, 1);
            *output = camera.release();
        }
    );
}

/**
 * @brief 从原生相机读取一幅独立图像。
 * @note 同一相机应在单一工作线程顺序使用；设备读取失败时返回错误且输出图像保持为空。
 * @param camera 已打开的原生相机句柄。
 * @param output 接收新建图像或相机句柄的有效输出地址，失败时保持为空。
 * @return 零表示成功，一表示无效参数，二表示算法或设备运行错误。
 */
int32_t DT_CALL dt_camera_read(dt_camera camera, dt_image* output)
{
    if (output)
    {
        *output = nullptr;
    }
    return guarded(
        [&]
        {
            if (!(camera && output))
            {
                throw std::invalid_argument("Camera or output is null");
            }
            auto frame = std::make_unique<cv::Mat>();
            if (!static_cast<cv::VideoCapture*>(camera)->read(*frame) || frame->empty())
            {
                throw std::runtime_error("Camera did not return a valid frame");
            }
            *output = frame.release();
        }
    );
}

/**
 * @brief 释放原生相机对象和底层采集资源。
 * @note 应在取帧工作结束后调用，只释放该库创建的句柄，空句柄可安全传入。
 * @param camera 已打开的原生相机句柄。
 * @return 无返回值。
 */
void DT_CALL dt_camera_release(dt_camera camera)
{
    delete static_cast<cv::VideoCapture*>(camera);
}

namespace
{
    /** @brief 转义类别名中的 JSON 控制字符，保留 UTF-8 字节。 */
    std::string json_string(const std::string& value)
    {
        std::ostringstream text;
        text << '"';
        for (const unsigned char character : value)
        {
            if (character == '"' || character == '\\')
            {
                text << '\\' << character;
            }
            else if (character < 0x20)
            {
                text << "\\u" << std::hex << std::setw(4) << std::setfill('0')
                     << static_cast<int>(character) << std::dec;
            }
            else
            {
                text << character;
            }
        }
        text << '"';
        return text.str();
    }
}

int32_t DT_CALL dt_yolo_create(
    const uint8_t* model,
    int32_t length,
    int32_t input_size,
    int32_t task,
    double confidence,
    double iou,
    const char* labels_utf8,
    dt_yolo* output
)
{
    if (output)
    {
        *output = nullptr;
    }
    return guarded(
        [&]
        {
            require(model && length > 0 && output, "YOLO model or output is null");
            require(
                input_size >= 32 && input_size <= 2048 && input_size % 32 == 0,
                "YOLO input size must be a multiple of 32 in [32, 2048]"
            );
            require(task >= 0 && task <= 6, "Invalid YOLO task");
            require(
                std::isfinite(confidence) && confidence > 0 && confidence <= 1 && std::isfinite(iou)
                    && iou > 0 && iou <= 1,
                "YOLO confidence and IoU must be in (0, 1]"
            );
            yolo::Config config;
            config.model_bytes.assign(model, model + length);
            config.imgsz = input_size;
            config.conf = static_cast<float>(confidence);
            config.iou = static_cast<float>(iou);
            config.task = task == 0 ? yolo::Task::Unknown : static_cast<yolo::Task>(task - 1);
            if (labels_utf8 && *labels_utf8)
            {
                std::istringstream lines(labels_utf8);
                std::string line;
                while (std::getline(lines, line))
                {
                    if (!line.empty() && line.back() == '\r')
                    {
                        line.pop_back();
                    }
                    config.names.push_back(line);
                }
            }
            auto predictor = std::make_unique<yolo::Predictor>(config);
            require(
                predictor->task() != yolo::Task::Unknown,
                "Cannot infer YOLO task; select it explicitly"
            );
            *output = predictor.release();
        }
    );
}

int32_t DT_CALL dt_yolo_predict(
    dt_yolo session, dt_image source, dt_image* annotated, uint8_t** json, int32_t* length
)
{
    // 两类资源都由本库分配；拒绝别名输出，防止覆盖已转移的句柄。
    if (annotated)
    {
        *annotated = nullptr;
    }
    if (json)
    {
        *json = nullptr;
    }
    if (length)
    {
        *length = 0;
    }
    return guarded(
        [&]
        {
            require(session && annotated && json && length, "YOLO session or output is null");
            require(
                static_cast<void*>(annotated) != static_cast<void*>(json)
                    && static_cast<void*>(annotated) != static_cast<void*>(length)
                    && static_cast<void*>(json) != static_cast<void*>(length),
                "YOLO outputs overlap"
            );
            const auto& original = image_of(source);
            auto canvas = std::make_unique<cv::Mat>();
            if (original.channels() == 1)
            {
                cv::cvtColor(original, *canvas, cv::COLOR_GRAY2BGR);
            }
            else if (original.channels() == 4)
            {
                cv::cvtColor(original, *canvas, cv::COLOR_BGRA2BGR);
            }
            else
            {
                *canvas = original.clone();
            }
            auto& predictor = *static_cast<yolo::Predictor*>(session);
            cv::Mat semantic;
            const auto predictions = predictor.predict(*canvas, semantic);
            const auto task = predictor.task();
            std::ostringstream report;
            report.imbue(std::locale::classic());
            report << "{\"Task\":" << json_string(yolo::TaskName(task)) << ",\"Detections\":[";
            bool first = true;
            int classification_y = 28;
            for (const auto& prediction : predictions)
            {
                require(
                    prediction.class_id >= 0 && std::isfinite(prediction.confidence)
                        && std::isfinite(prediction.angle),
                    "YOLO returned invalid numeric values"
                );
                const auto& names = predictor.names();
                const auto name = prediction.class_id < static_cast<int>(names.size())
                                      ? names[prediction.class_id]
                                      : std::to_string(prediction.class_id);
                const auto label = yolo::Label(name, prediction.confidence);
                const auto box = task == yolo::Task::Obb
                                     ? prediction.box
                                     : prediction.box & cv::Rect(0, 0, canvas->cols, canvas->rows);
                if (!prediction.mask.empty())
                {
                    yolo::DrawMask(*canvas, prediction.mask, prediction.class_id);
                }
                if (!prediction.keypoints.empty())
                {
                    yolo::DrawPose(*canvas, prediction.keypoints, prediction.keypoint_scores);
                }
                if (task == yolo::Task::Classify)
                {
                    cv::putText(
                        *canvas,
                        label,
                        {12, classification_y},
                        cv::FONT_HERSHEY_SIMPLEX,
                        0.7,
                        {0, 255, 0},
                        2,
                        cv::LINE_AA
                    );
                    classification_y += 28;
                }
                else if (task == yolo::Task::Obb)
                {
                    const auto& raw = prediction.box;
                    const cv::RotatedRect rotated(
                        cv::Point2f(raw.x + raw.width * 0.5f, raw.y + raw.height * 0.5f),
                        cv::Size2f(static_cast<float>(raw.width), static_cast<float>(raw.height)),
                        prediction.angle * 180.0f / static_cast<float>(CV_PI)
                    );
                    yolo::DrawObb(*canvas, rotated, label, prediction.class_id);
                }
                else if (!box.empty())
                {
                    yolo::DrawBox(*canvas, box, label, prediction.class_id);
                }
                if (!first)
                {
                    report << ',';
                }
                first = false;
                report << "{\"ClassId\":" << prediction.class_id
                       << ",\"Name\":" << json_string(name)
                       << ",\"Confidence\":" << prediction.confidence << ",\"X\":" << box.x
                       << ",\"Y\":" << box.y << ",\"Width\":" << box.width
                       << ",\"Height\":" << box.height << ",\"Angle\":" << prediction.angle
                       << ",\"Keypoints\":[";
                for (size_t index = 0; index < prediction.keypoints.size(); ++index)
                {
                    if (index > 0)
                    {
                        report << ',';
                    }
                    const auto& point = prediction.keypoints[index];
                    report << "{\"X\":" << point.x << ",\"Y\":" << point.y
                           << ",\"Confidence\":" << prediction.keypoint_scores[index] << '}';
                }
                report << "]}";
            }
            if (task == yolo::Task::Semantic)
            {
                yolo::DrawSemantic(*canvas, semantic);
            }
            report << "]}";
            const auto text = report.str();
            require(
                text.size() <= static_cast<size_t>(std::numeric_limits<int32_t>::max()),
                "YOLO report is too large"
            );
            auto buffer = std::make_unique<uint8_t[]>(text.size());
            std::memcpy(buffer.get(), text.data(), text.size());
            *length = static_cast<int32_t>(text.size());
            *json = buffer.release();
            *annotated = canvas.release();
        }
    );
}

void DT_CALL dt_yolo_release(dt_yolo session)
{
    delete static_cast<yolo::Predictor*>(session);
}
