using System.IO;
using System.Text.Json;
using DigitalTwinIndustrialAutomationPlatform.Interop;
using DigitalTwinIndustrialAutomationPlatform.Models;

namespace DigitalTwinIndustrialAutomationPlatform.Recognition
{
    public static class ProductStore
    {
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
        public static string IndexPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DigitalTwinIndustrialAutomationPlatform.NativeWpf",
            "product-library.json"
        );

        /// <summary>
        /// 保存产品参数、原图、处理图和二值图为一个完整档案。
        /// </summary>
        /// <remarks>
        /// 仅接受有效单目标测量；先写入暂存目录，全部成功后再移动为正式档案，失败时清理暂存内容。
        /// </remarks>
        /// <param name="parent">用于创建新产品档案的父目录。</param>
        /// <param name="name">用户输入的产品类别名称，去除两侧空白后再校验。</param>
        /// <param name="original">与参考测量对应的原始彩色样本。</param>
        /// <param name="measurement">已经完成并包含图像和几何特征的单目标测量结果。</param>
        /// <param name="recipe">与本次图像和参考特征对应的处理配方。</param>
        /// <returns>已经校验并包含档案目录的产品条目。</returns>
        public static ProductEntry Save(
            string parent,
            string name,
            NativeImage original,
            ProductMeasurement measurement,
            ProcessingSettings recipe
        )
        {
            name = name.Trim();
            if (!measurement.IsSingleTarget)
            {
                throw new ArgumentException("产品建档要求画面中恰好一个有效产品轮廓。");
            }

            var profile = new ProductProfile {
                Name = name,
                Area = measurement.Area,
                Perimeter = measurement.Perimeter,
                ImageWidth = original.Width,
                ImageHeight = original.Height,
                Recipe = recipe.Copy()
            };
            profile.Validate();
            Directory.CreateDirectory(parent);
            var safeName = new string(name.Select(
                                              c => Path.GetInvalidFileNameChars().Contains(c)
                                                           || "<>:\"/\\|?*".Contains(c)
                                                       ? '_'
                                                       : c
                                      )
                                          .ToArray())
                               .Trim('.', ' ');
            if (string.IsNullOrEmpty(safeName))
            {
                safeName = "product";
            }

            var final =
                Path.Combine(Path.GetFullPath(parent), $"product_{safeName}_{profile.Id:N}");
            var staging = final + ".staging";
            Directory.CreateDirectory(staging);
            try
            {
                WritePng(Path.Combine(staging, profile.OriginalImage), original);
                WritePng(Path.Combine(staging, profile.ProcessedImage), measurement.Processed);
                WritePng(Path.Combine(staging, profile.BinaryImage), measurement.Binary);
                File.WriteAllText(
                    Path.Combine(staging, "product.json"),
                    JsonSerializer.Serialize(profile, JsonOptions)
                );
                Directory.Move(staging, final);
                return new(profile, final);
            }
            catch
            {
                if (Directory.Exists(staging))
                {
                    Directory.Delete(staging, true);
                }

                throw;
            }
        }

        /// <summary>
        /// 把原生图像编码为无损图片并写入指定路径。
        /// </summary>
        /// <remarks>
        /// 文件路径只在托管层使用，编码由原生库完成，支持中文目录且不会修改输入图像。
        /// </remarks>
        /// <param name="path">要访问的完整文件路径。</param>
        /// <param name="image">待读取、显示或处理的原生图像。</param>
        private static void WritePng(string path, NativeImage image)
        {
            File.WriteAllBytes(path, image.Encode(".png"));
        }

        /// <summary>
        /// 读取并验证指定目录中的产品档案。
        /// </summary>
        /// <remarks>
        /// 限制参数文件大小，校验档案字段与三幅图像是否完整；不重新计算或静默修改参考特征。
        /// </remarks>
        /// <param name="directory">要访问的产品、测试或输出目录。</param>
        /// <returns>已经校验并包含档案目录的产品条目。</returns>
        public static ProductEntry Load(string directory)
        {
            directory = Path.GetFullPath(directory);
            var path = Path.Combine(directory, "product.json");
            if (new FileInfo(path).Length > 1048576)
            {
                throw new InvalidDataException("产品参数文件过大。");
            }

            var profile = JsonSerializer.Deserialize<ProductProfile>(File.ReadAllText(path))
                          ?? throw new InvalidDataException("产品类为空。");
            profile.Validate();
            foreach (var file in new[]
            {
                profile.OriginalImage,
                profile.ProcessedImage,
                profile.BinaryImage
            }

            )
            {
                if (!File.Exists(Path.Combine(directory, file)))
                {
                    throw new InvalidDataException($"产品类缺少图像：{file}");
                }
            }

            return new(profile, directory);
        }

        /// <summary>
        /// 查找指定位置可载入的产品目录。
        /// </summary>
        /// <remarks>
        /// 同时支持直接选择单产品目录和选择产品库根目录，并排除尚未提交的暂存目录。
        /// </remarks>
        /// <param name="directory">要访问的产品、测试或输出目录。</param>
        /// <returns>可以尝试载入且不属于暂存目录的产品路径集合。</returns>
        public static IEnumerable<string> Discover(string directory)
        {
            if (File.Exists(Path.Combine(directory, "product.json")))
            {
                return new[] { Path.GetFullPath(directory) };
            }

            return Directory.EnumerateDirectories(directory)
                .Where(
                    d => !d.EndsWith(".staging", StringComparison.OrdinalIgnoreCase)
                         && File.Exists(Path.Combine(d, "product.json"))
                )
                .ToArray();
        }

        /// <summary>
        /// 保存当前应用登记的产品目录清单。
        /// </summary>
        /// <remarks>
        /// 索引只记录路径，不复制产品数据；使用临时文件替换正式索引以避免留下半写入文件。
        /// </remarks>
        /// <param name="entries">当前应用需要登记的产品目录条目集合。</param>
        public static void SaveIndex(IEnumerable<ProductEntry> entries)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(IndexPath)!);
            var temporary = IndexPath + ".tmp";
            File.WriteAllText(
                temporary,
                JsonSerializer.Serialize(
                    entries.Select(p => p.DirectoryPath).ToArray(), JsonOptions
                )
            );
            File.Move(temporary, IndexPath, true);
        }

        /// <summary>
        /// 恢复已登记的产品目录并收集无法载入的项目。
        /// </summary>
        /// <remarks>
        /// 按产品身份去重，单个损坏目录不会阻止其他可用档案恢复到界面。
        /// </remarks>
        /// <returns>成功载入的产品条目与失效目录的错误说明。</returns>
        public static (List<ProductEntry> Entries, List<string> Errors) LoadIndex()
        {
            var entries = new List<ProductEntry>();
            var errors = new List<string>();
            if (!File.Exists(IndexPath))
            {
                return (entries, errors);
            }

            try
            {
                foreach (var path in JsonSerializer.Deserialize<string[]>(
                             File.ReadAllText(IndexPath)
                         )
                         ?? [])
                {
                    try
                    {
                        var entry = Load(path);
                        if (!entries.Any(e => e.Profile.Id == entry.Profile.Id))
                        {
                            entries.Add(entry);
                        }
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"{path}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                errors.Add(ex.Message);
            }

            return (entries, errors);
        }
    }
}
