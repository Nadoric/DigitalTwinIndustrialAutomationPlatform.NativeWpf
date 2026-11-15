using System.Globalization;
using DigitalTwinIndustrialAutomationPlatform.Interop;
using DigitalTwinIndustrialAutomationPlatform.Models;
using DigitalTwinIndustrialAutomationPlatform.Services;

namespace DigitalTwinIndustrialAutomationPlatform.Recognition
{
    /// <summary>
    /// 接管一次原生测量的两幅图像与几何特征。
    /// </summary>
    /// <remarks>
    /// 对象拥有标注图和二值图的释放责任；有效建档要求目标数为一且面积、周长均大于零。
    /// </remarks>
    /// <param name="processed">显示灰度背景和轮廓标注的原生图像。</param>
    /// <param name="binary">用于提取轮廓的原生二值图像。</param>
    /// <param name="count">达到最小面积条件的外轮廓数量。</param>
    /// <param name="area">单目标面积，单位为平方像素；非单目标时为零。</param>
    /// <param name="perimeter">单目标闭合周长，单位为像素；非单目标时为零。</param>
    public sealed class ProductMeasurement(
        NativeImage processed, NativeImage binary, int count, double area, double perimeter
    )
        : IDisposable
    {
        public NativeImage Processed { get; } = processed;
        public NativeImage Binary { get; } = binary;
        public int Count { get; } = count;
        public double Area { get; } = area;
        public double Perimeter { get; } = perimeter;
        public bool IsSingleTarget => Count == 1 && Area > 0 && Perimeter > 0;

        /// <summary>
        /// 释放测量结果拥有的标注图和二值图。
        /// </summary>
        /// <remarks>
        /// 两幅图像均由原生测量入口创建，结果对象结束使用后必须一并释放。
        /// </remarks>
        public void Dispose()
        {
            Processed.Dispose();
            Binary.Dispose();
        }
    }

    public static class ProductPipeline
    {
        // 建档和运行期调用同一算法；每个产品类携带自己的处理配方。
        /// <summary>
        /// 生成能够区分处理流程和全部测量参数的配方键。
        /// </summary>
        /// <remarks>
        /// 使用固定文化格式与完整浮点精度，确保同一帧只复用真正相同的配方测量结果。
        /// </remarks>
        /// <param name="s">当前图像处理配方。</param>
        /// <returns>采用固定数值格式生成的完整处理配方键。</returns>
        public static string RecipeKey(ProcessingSettings s)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"v3-gray-before-filter|{s.Filter}|{s.KernelSize}|{s.GaussianSigma:R}|{s.BilateralSigmaColor:R}|{s.BilateralSigmaSpace:R}|{s.Edge}|{s.DerivativeKernelSize}|{s.EdgeThreshold}|{s.CannyLow}|{s.CannyHigh}|{s.CloseEdgeGaps}|{s.EdgeClosingSize}|{s.Segmentation}|{s.Threshold}|{s.ThresholdUpper}|{s.Invert}|{s.MinArea:R}"
            );
        }

        /// <summary>
        /// 调用建档和识别共用的原生轮廓测量入口。
        /// </summary>
        /// <remarks>
        /// 只封装参数与结果传递，灰度、滤波、掩膜和几何计算全部在原生库执行。
        /// </remarks>
        /// <param name="source">输入原生图像；调用期间必须保持有效，函数不会修改其原始像素。</param>
        /// <param name="settings">本次操作使用的处理或运行参数。</param>
        /// <returns>同时持有标注图、二值图及轮廓特征的测量结果，使用后必须释放。</returns>
        public static ProductMeasurement Measure(NativeImage source, ProcessingSettings settings)
        {
            return NativeVision.Measure(source, settings);
        }

        /// <summary>
        /// 校验待识别产品集合的档案和流程版本。
        /// </summary>
        /// <remarks>
        /// 旧版彩色滤波参考特征必须重新建档，在打开相机和发送产品结果之前即予以拒绝。
        /// </remarks>
        /// <param name="profiles">本次识别使用的产品档案快照集合。</param>
        public static void ValidateRecognitionProfiles(IReadOnlyList<ProductProfile> profiles)
        {
            foreach (var profile in profiles)
            {
                profile.Validate();
                if (profile.RequiresReenrollment)
                {
                    throw new ArgumentException(
                        $"产品类“{profile.Name}”使用旧版处理流程。请载入样本，按灰度流程重新测量建档，再移出旧产品类后开始识别。"
                    );
                }
            }
        }

        /// <summary>
        /// 取得当前特征相对于参考值的百分比误差。
        /// </summary>
        /// <remarks>
        /// 委托原生实现执行有限数和参考值检查，保持建档与运行期间的误差计算一致。
        /// </remarks>
        /// <param name="current">当前测量的有限非负特征值。</param>
        /// <param name="reference">用于比较的有限正参考值。</param>
        /// <returns>当前特征相对于参考值的百分比误差。</returns>
        public static double RelativeError(double current, double reference)
        {
            return NativeVision.RelativeError(current, reference);
        }

        /// <summary>
        /// 将候选匹配与采样条件转换为业务识别结论。
        /// </summary>
        /// <remarks>
        /// 唯一匹配返回对应产品；多重匹配、分辨率不符或目标无效均生成明确说明而不允许发送。
        /// </remarks>
        /// <param name="matches">候选匹配数量或候选匹配集合。</param>
        /// <param name="sameResolution">是否存在与输入图像分辨率一致的参考产品。</param>
        /// <param name="validTarget">是否测得面积和周长均有效的单目标。</param>
        /// <param name="area">当前目标面积，单位为平方像素。</param>
        /// <param name="perimeter">当前目标闭合周长，单位为像素。</param>
        /// <returns>包含产品、测量值、误差和中文说明的业务识别结论。</returns>
        public static RecognitionDecision Decide(
            IReadOnlyList<MatchCandidate> matches,
            bool sameResolution,
            bool validTarget,
            double? area,
            double? perimeter
        )
        {
            var status = NativeVision.Decide(matches.Count, sameResolution, validTarget);
            if (status == RecognitionStatus.Recognized)
            {
                var m = matches[0];
                return new(
                    RecognitionStatus.Recognized,
                    m.Profile,
                    m.Area,
                    m.Perimeter,
                    m.AreaError,
                    m.PerimeterError,
                    $"识别成功：{m.Profile.Name}"
                );
            }

            if (status == RecognitionStatus.Ambiguous)
            {
                return new(
                    status,
                    null,
                    area,
                    perimeter,
                    null,
                    null,
                    "多个产品类同时符合误差，未发送："
                        + string.Join("、", matches.Select(m => m.Profile.Name))
                );
            }

            return new(
                status,
                null,
                area,
                perimeter,
                null,
                null,
                !sameResolution ? "采样分辨率与产品类不一致，未发送"
                : !validTarget  ? "无有效单目标或存在多个目标，未发送"
                                : "未匹配到产品类，未发送"
            );
        }

        /// <summary>
        /// 按产品分辨率和配方分组完成一帧图像的识别。
        /// </summary>
        /// <remarks>
        /// 同配方共享一次测量，分别比较每个产品的双特征容差，并为最终状态保留适当的显示图像。
        /// </remarks>
        /// <param name="source">输入原生图像；调用期间必须保持有效，函数不会修改其原始像素。</param>
        /// <param name="profiles">本次识别使用的产品档案快照集合。</param>
        /// <param name="settings">本次操作使用的处理或运行参数。</param>
        /// <param name="token">用于中止等待或后台工作的取消令牌。</param>
        /// <returns>包含显示图像与识别结论的结果对象，使用后必须释放。</returns>
        public static RecognitionFrame Recognize(
            NativeImage source,
            IReadOnlyList<ProductProfile> profiles,
            AutomationSettings settings,
            CancellationToken token
        )
        {
            settings.Validate();
            ValidateRecognitionProfiles(profiles);
            var matches = new List<MatchCandidate>();
            bool sameResolution = false;
            bool validTarget = false;
            double? area = null;
            double? perimeter = null;
            NativeImage? display = null;
            NativeImage? winner = null;
            bool empty = true;
            try
            {
                foreach (var group in profiles
                             .Where(
                                 p => p.ImageWidth == source.Width && p.ImageHeight == source.Height
                             )
                             .GroupBy(p => RecipeKey(p.Recipe)))
                {
                    token.ThrowIfCancellationRequested();
                    sameResolution = true;
                    using var measurement = Measure(source, group.First().Recipe);
                    empty &= measurement.Count == 0;
                    display ??= measurement.Processed.Clone();
                    if (!measurement.IsSingleTarget)
                    {
                        continue;
                    }

                    validTarget = true;
                    area ??= measurement.Area;
                    perimeter ??= measurement.Perimeter;
                    foreach (var profile in group)
                    {
                        if (NativeVision.MatchFeatures(
                                measurement.Area,
                                measurement.Perimeter,
                                profile,
                                settings,
                                out var ae,
                                out var pe
                            ))
                        {
                            matches.Add(
                                new(profile, measurement.Area, measurement.Perimeter, ae, pe)
                            );
                            winner?.Dispose();
                            winner = measurement.Processed.Clone();
                        }
                    }
                }

                var decision = Decide(matches, sameResolution, validTarget, area, perimeter);
                if (matches.Count == 1)
                {
                    display?.Dispose();
                    display = winner;
                    winner = null;
                }

                display ??= source.Clone();
                var frame = new RecognitionFrame(display, decision) { IsEmpty = sameResolution && empty };
                display = null;
                return frame;
            }
            finally
            {
                display?.Dispose();
                winner?.Dispose();
            }
        }
    }

    /// <summary>
    /// 接管一帧识别显示图像并保存对应判定。
    /// </summary>
    /// <remarks>
    /// 图像随结果对象释放；判定本身为托管数据，可以复制到运行记录中长期保留。
    /// </remarks>
    /// <param name="image">需要由该结果对象释放的识别显示图。</param>
    /// <param name="decision">与此帧对应的产品识别结论。</param>
    public sealed class RecognitionFrame(NativeImage image, RecognitionDecision decision)
        : IDisposable
    {
        public NativeImage Image { get; } = image;
        public RecognitionDecision Decision { get; } = decision;
        public bool IsEmpty { get; init; }

        /// <summary>
        /// 释放当前识别帧持有的显示图像。
        /// </summary>
        /// <remarks>
        /// 识别结论为托管数据，可在需要时保留；图像句柄只在该结果对象的使用范围内有效。
        /// </remarks>
        public void Dispose()
        {
            Image.Dispose();
        }
    }
}
