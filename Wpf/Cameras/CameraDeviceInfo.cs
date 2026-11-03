namespace DigitalTwinIndustrialAutomationPlatform.Cameras
{
    /// <summary>
    /// 保存一台候选相机的身份、来源与可采集状态。
    /// </summary>
    /// <remarks>
    /// 设备选择优先使用稳定标识；编号可能随插拔变化，开始连接前仍需重新解析。
    /// </remarks>
    /// <param name="Id">用于重新识别设备的稳定标识。</param>
    /// <param name="Name">展示给用户的设备名称。</param>
    /// <param name="DevicePath">系统或视频采集接口返回的设备路径。</param>
    /// <param name="CaptureIndex">当前视频采集编号；仅支持厂商接口的设备为空。</param>
    /// <param name="Provider">设备信息的枚举来源。</param>
    /// <param name="CanCapture">是否支持当前已经接入的采集流程。</param>
    /// <param name="Status">说明可用性、标识缺失或驱动问题的中文状态。</param>
    public sealed record CameraDeviceInfo(
        string Id,
        string Name,
        string DevicePath,
        int? CaptureIndex,
        string Provider,
        bool CanCapture,
        string Status
    )
    {
        public string IndexText => CaptureIndex?.ToString() ?? "—";
    }

    /// <summary>
    /// 汇总一次相机扫描的候选清单与警告。
    /// </summary>
    /// <remarks>
    /// 部分补充枚举失败不影响已发现的设备，界面可以同时显示可用结果和扫描说明。
    /// </remarks>
    /// <param name="Devices">合并且完成去重的设备清单。</param>
    /// <param name="Warnings">扫描各来源时产生的非致命警告。</param>
    public sealed record
    CameraScanResult(IReadOnlyList<CameraDeviceInfo> Devices, IReadOnlyList<string> Warnings);

    public static class CameraIdentity
    {
        /// <summary>
        /// 将不同枚举接口返回的设备路径转换为可比较的标识。
        /// </summary>
        /// <remarks>
        /// 统一大小写和路径分隔形式，并移除接口包装，使系统设备清单与视频设备清单能够去重。
        /// </remarks>
        /// <param name="path">设备接口路径或系统设备标识，用于统一格式与去重。</param>
        /// <returns>可用于不区分大小写比较和去重的规范设备标识。</returns>
        public static string Normalize(string? path)
        {
            var value = (path ?? string.Empty).Trim().ToLowerInvariant();
            if (value.StartsWith("@device:pnp:"))
            {
                value = value[12..];
            }

            if (value.StartsWith(@"\\?\"))
            {
                value = value[4..];
            }

            value = value.Replace('#', '\\');
            var interfaceSuffix = value.IndexOf(@"\{", StringComparison.Ordinal);
            return interfaceSuffix >= 0 ? value[..interfaceSuffix] : value;
        }

        /// <summary>
        /// 从当前设备清单中解析用户选择的稳定标识。
        /// </summary>
        /// <remarks>
        /// 只允许连接标识一致且支持采集的设备；缺失或仅支持厂商接口的候选设备会被明确拒绝。
        /// </remarks>
        /// <param name="id">用户选择的稳定设备标识。</param>
        /// <param name="devices">当前枚举到的设备清单。</param>
        /// <returns>与稳定标识匹配且支持当前采集流程的设备。</returns>
        public static CameraDeviceInfo Resolve(string id, IReadOnlyList<CameraDeviceInfo> devices)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new InvalidOperationException("请先在“采集 → 连接相机”中选择设备。");
            }

            var selected = devices.FirstOrDefault(
                d => d.CanCapture && string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase)
            );
            return selected
                   ?? throw new InvalidOperationException(
                       "所选相机未找到或已拔出，请刷新相机列表后重新选择。不会自动切换到其他设备。"
                   );
        }

        /// <summary>
        /// 判断系统设备是否可能属于相机或图像采集设备。
        /// </summary>
        /// <remarks>
        /// 结合设备类别、名称和厂商信息补充工业相机候选项，此判断不表示设备已经具备可用采集接口。
        /// </remarks>
        /// <param name="name">系统枚举返回的设备名称。</param>
        /// <param name="category">系统设备类别或设备枚举类别标识。</param>
        /// <param name="manufacturer">系统报告的设备厂商信息。</param>
        /// <returns>类别、名称或厂商信息符合相机候选规则时返回真；不代表已验证设备可以采集。</returns>
        public static bool IsCameraCandidate(string name, string category, string manufacturer)
        {
            if (category.Equals("Camera", StringComparison.OrdinalIgnoreCase)
                || category.Equals("Image", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var description = name + " " + manufacturer;
            string[] keywords = [
                "camera",
                "webcam",
                "相机",
                "摄像",
                "海康机器人",
                "hikrobot",
                "basler",
                "大恒",
                "daheng",
                "mindvision",
                "迈德威视",
                "allied vision",
                "the imaging source",
                "ids imaging",
                "gige vision",
                "genicam",
                "flir",
                "teledyne",
                "point grey",
                "baumer",
                "ueye",
                "dalsa",
                "euresys",
                "图像采集",
                "工业视觉"
            ];
            return keywords.Any(
                keyword => description.Contains(keyword, StringComparison.OrdinalIgnoreCase)
            );
        }
    }
}
