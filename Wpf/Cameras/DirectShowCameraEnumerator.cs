using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;

namespace DigitalTwinIndustrialAutomationPlatform.Cameras
{
    /// <summary>只枚举元数据，不逐个打开设备。顺序与 OpenCV DirectShow 后端编号一致。</summary>
    [SupportedOSPlatform("windows")]
    public static class DirectShowCameraEnumerator
    {
        private static readonly Guid SystemDeviceEnum = new("62BE5D10-60EB-11D0-BD3B-00A0C911CE86");
        private static readonly Guid VideoInputCategory =
            new("860BB310-5D01-11D0-BD3B-00A0C911CE86");
        private static readonly Guid PropertyBagId = new("55272A00-42CB-11CE-8135-00AA004BB851");

        /// <summary>
        /// 枚举视频输入设备的名称、路径和采集编号。
        /// </summary>
        /// <remarks>
        /// 仅读取设备元数据，不逐个打开相机；即使单个设备的元数据读取失败，也保留原有编号顺序并释放组件对象。
        /// </remarks>
        /// <returns>按采集编号顺序排列的视频输入设备清单。</returns>
        public static IReadOnlyList<CameraDeviceInfo> Enumerate()
        {
            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("相机枚举需要 Windows。");
            }

            object? owner = null;
            IEnumMoniker? monikers = null;
            var devices = new List<CameraDeviceInfo>();
            try
            {
                owner = Activator.CreateInstance(Type.GetTypeFromCLSID(SystemDeviceEnum, true)!);
                var category = VideoInputCategory;
                var status =
                    ((ICreateDevEnum)owner!).CreateClassEnumerator(ref category, out monikers, 0);
                if (status == 1 || monikers is null)
                {
                    return devices;
                }

                Marshal.ThrowExceptionForHR(status);
                var item = new IMoniker[1];
                int index = 0;
                while (monikers.Next(1, item, IntPtr.Zero) == 0)
                {
                    var moniker = item[0];
                    object? bagObject = null;
                    string display = string.Empty;
                    string name = string.Empty;
                    string path = string.Empty;
                    try
                    {
                        try
                        {
                            moniker.GetDisplayName(null!, null!, out display);
                        }
                        catch (COMException)
                        {
                        }

                        try
                        {
                            var iid = PropertyBagId;
                            moniker.BindToStorage(null!, null!, ref iid, out bagObject);
                            var bag = (IPropertyBag)bagObject;
                            name = Read(bag, "FriendlyName");
                            path = Read(bag, "DevicePath");
                            if (string.IsNullOrWhiteSpace(name))
                            {
                                name = Read(bag, "Description");
                            }
                        }
                        catch (COMException)
                        {
                        }

                        var stable = !string.IsNullOrWhiteSpace(path) ? path : display;
                        var identifiable = !string.IsNullOrWhiteSpace(stable);
                        devices.Add(
                            new("dshow:" + (identifiable ? stable : $"unidentified:{index}"),
                                string.IsNullOrWhiteSpace(name) ? $"视频采集设备 #{index}" : name,
                                path,
                                index,
                                "DirectShow",
                                identifiable,
                                identifiable ? "可选择连接（连接时验证采集）"
                                             : "设备标识不可读，无法可靠选择")
                        );
                    }
                    finally
                    {
                        Release(bagObject);
                        Release(moniker);
                    }

                    index++; // 不因元数据读取失败而压缩设备编号。
                }

                return devices;
            }
            finally
            {
                Release(monikers);
                Release(owner);
            }
        }

        /// <summary>
        /// 从设备属性包中读取指定元数据。
        /// </summary>
        /// <remarks>
        /// 属性读取失败或值为空时返回空字符串，让调用方可以继续尝试备用名称或路径字段。
        /// </remarks>
        /// <param name="bag">当前设备的组件属性包。</param>
        /// <param name="key">属性键名称或命令快捷键。</param>
        /// <returns>读取到的属性文本；属性不存在或读取失败时为空字符串。</returns>
        private static string Read(IPropertyBag bag, string key)
        {
            return bag.Read(key, out var value, IntPtr.Zero) >= 0
                       ? value?.ToString() ?? string.Empty
                       : string.Empty;
        }

        /// <summary>
        /// 释放由设备枚举创建的组件对象引用。
        /// </summary>
        /// <remarks>
        /// 先检查对象非空且属于组件对象，再执行最终释放，避免将普通托管对象交给组件释放接口。
        /// </remarks>
        /// <param name="value">读取、写入或待释放的对象。</param>
        private static void Release(object? value)
        {
            if (value is not null && Marshal.IsComObject(value))
            {
                Marshal.FinalReleaseComObject(value);
            }
        }

        [ComImport,
         Guid("29840822-5B84-11D0-BD3B-00A0C911CE86"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ICreateDevEnum
        {
            /// <summary>
            /// 调用系统组件接口创建指定设备类别的枚举器。
            /// </summary>
            /// <remarks>
            /// 保留原始状态码，由上层区分没有设备和组件调用失败；该声明的参数布局必须与系统接口一致。
            /// </remarks>
            /// <param name="category">系统设备类别或设备枚举类别标识。</param>
            /// <param name="enumerator">接收指定设备类别枚举器的输出参数。</param>
            /// <param name="flags">系统接口保留的枚举选项。</param>
            /// <returns>系统组件接口返回的原始状态码。</returns>
            [PreserveSig]
            int CreateClassEnumerator(
                [In] ref Guid category,
                [MarshalAs(UnmanagedType.Interface)] out IEnumMoniker? enumerator,
                int flags
            );
        }

        [ComImport,
         Guid("55272A00-42CB-11CE-8135-00AA004BB851"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyBag
        {
            /// <summary>
            /// 调用设备属性包接口读取具名属性。
            /// </summary>
            /// <remarks>
            /// 返回系统状态码并输出属性值；错误日志参数可为空，调用方据状态码决定是否采用该属性。
            /// </remarks>
            /// <param name="name">需要访问的组件属性名称。</param>
            /// <param name="value">读取、写入或待释放的对象。</param>
            /// <param name="errorLog">系统属性接口使用的可选错误日志地址。</param>
            /// <returns>系统组件接口返回的原始状态码。</returns>
            [PreserveSig]
            int Read(
                [MarshalAs(UnmanagedType.LPWStr)] string name,
                [MarshalAs(UnmanagedType.Struct)] out object? value,
                IntPtr errorLog
            );
            /// <summary>
            /// 调用设备属性包接口写入具名属性。
            /// </summary>
            /// <remarks>
            /// 保留完整的系统接口布局供组件互操作使用，当前设备枚举流程只读取属性，不主动写入。
            /// </remarks>
            /// <param name="name">需要访问的组件属性名称。</param>
            /// <param name="value">读取、写入或待释放的对象。</param>
            /// <returns>系统组件接口返回的原始状态码。</returns>
            [PreserveSig]
            int Write([MarshalAs(UnmanagedType.LPWStr)] string name, [
                In,
                MarshalAs(UnmanagedType.Struct)
            ] ref object value);
        }
    }
}
