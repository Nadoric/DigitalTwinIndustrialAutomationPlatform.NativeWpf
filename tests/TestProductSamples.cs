using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using DigitalTwinIndustrialAutomationPlatform.Interop;
using DigitalTwinIndustrialAutomationPlatform.Models;
using DigitalTwinIndustrialAutomationPlatform.Recognition;

internal static class TestProductSamples
{
    /// <summary>生成与沙盘 Disc / Block / Plate 对应的完整档案；更新时保留身份和目录。</summary>
    public static void Create(string directory, bool updateExisting = false)
    {
        directory = Path.GetFullPath(directory);
        if (!updateExisting && Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any())
        {
            throw new IOException("目标目录已有内容，请指定新的空目录，避免覆盖已有测试档案。");
        }

        string productsDirectory = Path.Combine(directory, "products");
        string framesDirectory = Path.Combine(directory, "frames");
        ProductEntry[] previous = [];
        if (updateExisting)
        {
            previous = ProductStore.Discover(productsDirectory).Select(ProductStore.Load)
                .OrderBy(entry => Path.GetFileName(entry.DirectoryPath), StringComparer.OrdinalIgnoreCase).ToArray();
            if (previous.Length != 3)
            {
                throw new InvalidOperationException("更新目录必须正好包含原有三个测试产品。");
            }

            string backupDirectory = Path.GetFullPath("artifacts/backups");
            Directory.CreateDirectory(backupDirectory);
            string backup = Path.Combine(backupDirectory,
                $"test-products_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.zip");
            ZipFile.CreateFromDirectory(directory, backup);
            Console.WriteLine("Previous samples backed up: " + backup);
        }

        Directory.CreateDirectory(productsDirectory);
        Directory.CreateDirectory(framesDirectory);
        string[] names = ["测试产品A_圆形轴套", "测试产品B_矩形壳体", "测试产品C_方形盖板"];
        string[] kinds = ["Disc", "Block", "Plate"];
        var recipe = new ProcessingSettings
        {
            Filter = FilterKind.None,
            Threshold = 160,
            Invert = false,
            MinArea = 80
        };
        var entries = new List<ProductEntry>();
        var imageBytes = new List<byte[]>();
        for (int shape = 0; shape < names.Length; shape++)
        {
            using var image = Draw(shape);
            using var measured = ProductPipeline.Measure(image, recipe);
            if (!measured.IsSingleTarget)
            {
                throw new InvalidOperationException("沙盘样例没有测得唯一外轮廓：" + names[shape]);
            }

            entries.Add(updateExisting
                ? Update(previous[shape], names[shape], image, measured, recipe)
                : ProductStore.Save(productsDirectory, names[shape], image, measured, recipe));
            imageBytes.Add(image.Encode(".png"));
        }

        var profiles = entries.Select(entry => ProductStore.Load(entry.DirectoryPath).Profile).ToArray();
        var settings = new AutomationSettings
        {
            UseTwinSimulation = true,
            SamplingHz = 2,
            StableFrames = 3,
            AreaTolerancePercent = 5,
            PerimeterTolerancePercent = 5
        };
        var results = new List<object>();
        for (int index = 0; index < entries.Count; index++)
        {
            using var original = NativeImage.Decode(imageBytes[index]);
            using var result = ProductPipeline.Recognize(original, profiles, settings, default);
            if (result.Decision.Status != RecognitionStatus.Recognized
                || result.Decision.Product?.Id != profiles[index].Id)
            {
                throw new InvalidOperationException("测试产品不能唯一识别：" + names[index]);
            }

            results.Add(new
            {
                profiles[index].Name,
                profiles[index].Id,
                profiles[index].Area,
                profiles[index].Perimeter,
                Width = original.Width,
                Height = original.Height,
                Status = result.Decision.Status.ToString(),
                TwinKind = kinds[index],
                RecommendedBin = ((char)('A' + index)).ToString(),
                Directory = Path.GetRelativePath(directory, entries[index].DirectoryPath)
            });
            Console.WriteLine($"PASS: {names[index]} · area={profiles[index].Area:F2}"
                + $" · perimeter={profiles[index].Perimeter:F2} · unique match");
        }

        using var empty = Draw(-1);
        using var emptyResult = ProductPipeline.Recognize(empty, profiles, settings, default);
        if (!emptyResult.IsEmpty)
        {
            throw new InvalidOperationException("回放空场不能被正确识别。");
        }

        byte[] emptyBytes = empty.Encode(".png");
        int sequence = 0;
        void AddFrames(byte[] image, int count)
        {
            for (int index = 0; index < count; index++)
            {
                File.WriteAllBytes(Path.Combine(framesDirectory, $"frame_{sequence:D4}.png"), image);
                sequence++;
            }
        }

        AddFrames(emptyBytes, 4);
        foreach (byte[] bytes in imageBytes)
        {
            AddFrames(bytes, 6);
            AddFrames(emptyBytes, 4);
        }

        var json = new JsonSerializerOptions { WriteIndented = true };
        File.WriteAllText(Path.Combine(directory, "twin-routes.json"), JsonSerializer.Serialize(
            profiles.Select((profile, index) => new { ProductId = profile.Id, Bin = index }).ToArray(), json));
        File.WriteAllText(Path.Combine(directory, "validation.json"), JsonSerializer.Serialize(new
        {
            GeneratedAt = DateTimeOffset.Now,
            OpenCvVersion = NativeVision.OpenCvVersion,
            AreaTolerancePercent = 5,
            PerimeterTolerancePercent = 5,
            Products = results,
            EmptyFrameVerified = true,
            PlaybackFrameCount = sequence
        }, json));
        var description = new StringBuilder();
        description.AppendLine("# 三产品测试样例");
        description.AppendLine();
        description.AppendLine("平台点击“加载产品库”，选择本目录的 products，一次导入三个产品类。");
        description.AppendLine("图片均为 320×240，深灰背景、彩色物料，使用轮廓引擎；不需要 YOLO 模型。");
        description.AppendLine("外形与颜色依次对应沙盘蓝色圆形轴套、绿色矩形壳体、紫色方形盖板；轴套含中央孔。");
        description.AppendLine();
        description.AppendLine("| 产品 | 面积 px² | 周长 px | 建议沙盘料仓 |");
        description.AppendLine("|---|---:|---:|---|");
        for (int index = 0; index < entries.Count; index++)
        {
            var profile = profiles[index];
            description.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| {profile.Name} | {profile.Area:F2} | {profile.Perimeter:F2} | {(char)('A' + index)} |"));
        }

        description.AppendLine();
        description.AppendLine("每类均包含 product.json、original.png、processed.png、binary.png。");
        description.AppendLine("产品编号和目录在更新时保留。目录名可能沿用旧称，界面名称以 product.json 为准。");
        description.AppendLine("已经导入旧档案时请重新加载 products 或重启平台，刷新名称、配方与测量参考值。");
        description.AppendLine("连接沙盘后直接开始自动识别，默认循环产品原图，无需相机或回放目录。");
        description.AppendLine("需要自定义回放时再选择 frames；稳定采样数 3、采样频率 2 Hz、面积/周长容差各 5%、完成超时 30 秒。");
        description.AppendLine("frames 共 34 帧：4 帧空场，然后每类 6 帧驻留和 4 帧空场；预期三个产品各提交一次。");
        description.AppendLine("沙盘勾选“跟随平台”，连接平台后将三个产品分别映射到 A/B/C 仓，再开始自动识别。");
        description.AppendLine("测试时仅保留这三个产品，避免其他同特征配方歧义或分辨率不一致；移出产品不会删除原档案。");
        description.AppendLine("已使用实际 C++ DLL 验证三个产品在共同产品库内各自唯一匹配，空场识别正常，结果见 validation.json。");
        description.AppendLine("平台面积/周长由 OpenCV 外轮廓重新测量，与沙盘演示使用的像素计数/四邻域周长算法不同，不直接照抄数值。");
        description.AppendLine("twin-routes.json 给出三个稳定 GUID 到 A/B/C 仓的映射，供核对，不自动覆盖沙盘设置。");
        File.WriteAllText(Path.Combine(directory, "README.md"), description.ToString(), new UTF8Encoding(false));
        Console.WriteLine("Created 3 products and 34 playback frames: " + directory);
    }

    private static ProductEntry Update(ProductEntry entry, string name, NativeImage original,
        ProductMeasurement measurement, ProcessingSettings recipe)
    {
        var profile = JsonSerializer.Deserialize<ProductProfile>(JsonSerializer.Serialize(entry.Profile))!;
        profile.Name = name;
        profile.SchemaVersion = 2;
        profile.Area = measurement.Area;
        profile.Perimeter = measurement.Perimeter;
        profile.ImageWidth = original.Width;
        profile.ImageHeight = original.Height;
        profile.Recipe = recipe.Copy();
        profile.Validate();
        File.WriteAllBytes(Path.Combine(entry.DirectoryPath, profile.OriginalImage), original.Encode(".png"));
        File.WriteAllBytes(Path.Combine(entry.DirectoryPath, profile.ProcessedImage), measurement.Processed.Encode(".png"));
        File.WriteAllBytes(Path.Combine(entry.DirectoryPath, profile.BinaryImage), measurement.Binary.Encode(".png"));
        File.WriteAllText(Path.Combine(entry.DirectoryPath, "product.json"),
            JsonSerializer.Serialize(profile, new JsonSerializerOptions { WriteIndented = true }));
        return new ProductEntry(profile, entry.DirectoryPath);
    }

    private static NativeImage Draw(int shape)
    {
        var pixels = Enumerable.Repeat((byte)24, 320 * 240 * 3).ToArray();
        for (int y = 0; y < 240; y++)
        {
            for (int x = 0; x < 320; x++)
            {
                bool foreground = shape switch
                {
                    0 => (x - 160) * (x - 160) + (y - 120) * (y - 120) <= 34 * 34,
                    1 => Math.Abs(x - 160) <= 45 && Math.Abs(y - 120) <= 26,
                    2 => Math.Abs(x - 160) <= 25 && Math.Abs(y - 120) <= 25,
                    _ => false
                };
                if (!foreground)
                {
                    continue;
                }

                bool hole = shape == 0
                    && (x - 160) * (x - 160) + (y - 120) * (y - 120) <= 14 * 14;
                var color = hole ? (B: (byte)91, G: (byte)68, R: (byte)38)
                    : shape switch
                    {
                        0 => (B: (byte)242, G: (byte)183, R: (byte)89),
                        1 => (B: (byte)182, G: (byte)213, R: (byte)95),
                        _ => (B: (byte)240, G: (byte)154, R: (byte)183)
                    };
                int position = (y * 320 + x) * 3;
                pixels[position] = color.B;
                pixels[position + 1] = color.G;
                pixels[position + 2] = color.R;
            }
        }

        return NativeImage.FromPixels(pixels, 320, 240, 3);
    }
}
