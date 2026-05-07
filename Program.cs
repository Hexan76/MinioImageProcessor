using Minio;
using Minio.DataModel.Args;

using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Bmp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Tiff;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

using SkiaSharp;
using Svg.Skia;

using System.Diagnostics;

using ImageSharpImage = SixLabors.ImageSharp.Image;

internal class Program
{
    public static Stopwatch sw = Stopwatch.StartNew();

    static int processed = 0;
    static int uploaded = 0;
    static int skipped = 0;

    // cache watermark
    static Image<Rgba32>? CachedWatermark;

    private static async Task Main(string[] args)
    {
        Debugger.Launch();

        var config = ParseArgs(args);

        // preload watermark once
        if (File.Exists(config.WatermarkSvgPath))
        {
            CachedWatermark = LoadSvgAsImage(config.WatermarkSvgPath);
        }

        var remoteClient = new MinioClient()
            .WithEndpoint(config.RemoteUrl)
            .WithCredentials(config.RemoteAccessKey, config.RemoteSecret)
            .WithSSL()
            .Build();

        var localClient = new MinioClient()
            .WithEndpoint(config.LocalUrl)
            .WithCredentials(config.LocalAccessKey, config.LocalSecret)
            .Build();

        var observable = remoteClient.ListObjectsEnumAsync(
            new ListObjectsArgs()
                .WithBucket(config.RemoteBucket)
                .WithRecursive(true)
        );

        await foreach (var item in observable)
        {
            var key = item.Key;

            if (!IsSupportedImage(key))
            {
                skipped++;
                continue;
            }

            if (IsAlreadyProcessed(key))
            {
                skipped++;
                continue;
            }

            processed++;

            try
            {
                await Process(
                    remoteClient,
                    localClient,
                    config,
                    key
                );

                uploaded += 2;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"ERROR {key}");
                Console.WriteLine(ex);
            }
        }

        Console.WriteLine("========== DONE ==========");
        Console.WriteLine($"Processed : {processed}");
        Console.WriteLine($"Uploaded  : {uploaded}");
        Console.WriteLine($"Skipped   : {skipped}");
    }

    // ================= PROCESS =================

    static async Task Process(
        IMinioClient remote,
        IMinioClient local,
        AppConfig cfg,
        string key)
    {
        Console.WriteLine($"Processing: {key}");

        sw.Restart();

        using var ms = new MemoryStream();

        await remote.GetObjectAsync(
            new GetObjectArgs()
                .WithBucket(cfg.RemoteBucket)
                .WithObject(key)
                .WithCallbackStream(s => s.CopyTo(ms))
        );

        ms.Position = 0;

        // IMPORTANT:
        // keep original image format
        IImageFormat format;

        using var image = await Image.LoadAsync(ms);

        format = image.Metadata.DecodedImageFormat;

        Console.WriteLine($"LoadImage : {sw.Elapsed}");

        // ================= WATERMARK =================

        using var watermark = image.Clone(c => { });

        ApplySvgWatermark(watermark);

        Console.WriteLine($"Watermark : {sw.Elapsed}");

        await Upload(
            local,
            cfg.LocalBucket,
            BuildKey(key, "watermark"),
            watermark,
            format
        );

        // ================= THUMBNAIL =================

        using var thumb = image.Clone(c => { });

        thumb.Mutate(x =>
        {
            x.Resize(new ResizeOptions
            {
                Mode = ResizeMode.Max,
                Size = new Size(300, 300)
            });
        });

        Console.WriteLine($"Thumbnail : {sw.Elapsed}");

        await Upload(
            local,
            cfg.LocalBucket,
            BuildKey(key, "thumbnail"),
            thumb,
            format
        );

        Console.WriteLine($"Done      : {sw.Elapsed}");
    }

    // ================= WATERMARK =================

    static void ApplySvgWatermark(Image image)
    {
        if (CachedWatermark == null)
            return;

        using var svg = CachedWatermark.Clone();

        var wmWidth = image.Width / 4;
        var wmHeight = svg.Height * wmWidth / svg.Width;

        svg.Mutate(x =>
        {
            x.Resize(wmWidth, wmHeight);
        });

        var position = new Point(
            (image.Width - wmWidth) / 2,
            (image.Height - wmHeight) / 2
        );

        image.Mutate(ctx =>
        {
            ctx.DrawImage(svg, position, 0.5f);
        });
    }

    static Image<Rgba32> LoadSvgAsImage(string path)
    {
        var svg = new SKSvg();

        svg.Load(path);

        var picture = svg.Picture;

        var bounds = picture.CullRect;

        var width = Math.Max(1, (int)bounds.Width);
        var height = Math.Max(1, (int)bounds.Height);

        using var bitmap = new SKBitmap(width, height);

        using var canvas = new SKCanvas(bitmap);

        canvas.Clear(SKColors.Transparent);

        canvas.DrawPicture(picture);

        canvas.Flush();

        using var image = SKImage.FromBitmap(bitmap);

        using var data = image.Encode(SKEncodedImageFormat.Png, 100);

        return Image.Load<Rgba32>(data.AsStream());
    }

    // ================= UPLOAD =================

    static async Task Upload(
        IMinioClient client,
        string bucket,
        string key,
        Image img,
        IImageFormat format)
    {
        using var ms = new MemoryStream();

        await SaveWithOriginalFormat(img, ms, format);

        ms.Position = 0;

        await client.PutObjectAsync(
            new PutObjectArgs()
                .WithBucket(bucket)
                .WithObject(key)
                .WithStreamData(ms)
                .WithObjectSize(ms.Length)
                .WithContentType(GetContentType(format))
        );
    }

    static async Task SaveWithOriginalFormat(
        Image img,
        Stream stream,
        IImageFormat format)
    {
        switch (format.Name)
        {
            case "JPEG":
                await img.SaveAsync(
                    stream,
                    new JpegEncoder
                    {
                        Quality = 100,
                        Interleaved = true
                    });
                break;

            case "PNG":
                await img.SaveAsync(
                    stream,
                    new PngEncoder());
                break;

            case "WEBP":
                await img.SaveAsync(
                    stream,
                    new WebpEncoder
                    {
                        Quality = 100
                    });
                break;

            case "BMP":
                await img.SaveAsync(
                    stream,
                    new BmpEncoder());
                break;

            case "TIFF":
                await img.SaveAsync(
                    stream,
                    new TiffEncoder());
                break;

            default:
                await img.SaveAsPngAsync(stream);
                break;
        }
    }

    static string GetContentType(IImageFormat format)
    {
        return format.Name switch
        {
            "JPEG" => "image/jpeg",
            "PNG" => "image/png",
            "WEBP" => "image/webp",
            "BMP" => "image/bmp",
            "TIFF" => "image/tiff",
            _ => "application/octet-stream"
        };
    }

    // ================= HELPERS =================

    static bool IsSupportedImage(string key)
    {
        key = key.ToLower();

        return key.EndsWith(".jpg") ||
               key.EndsWith(".jpeg") ||
               key.EndsWith(".png") ||
               key.EndsWith(".webp") ||
               key.EndsWith(".bmp") ||
               key.EndsWith(".tiff");
    }

    static bool IsAlreadyProcessed(string key)
    {
        return key.Contains("_watermark") ||
               key.Contains("_thumbnail");
    }

    static string BuildKey(string key, string suffix)
    {
        var ext = Path.GetExtension(key);

        var name = Path.GetFileNameWithoutExtension(key);

        var dir = Path.GetDirectoryName(key)?.Replace("\\", "/");

        return string.IsNullOrWhiteSpace(dir)
            ? $"{name}_{suffix}{ext}"
            : $"{dir}/{name}_{suffix}{ext}";
    }

    // ================= CONFIG =================

    class AppConfig
    {
        public string RemoteUrl { get; set; } = "";

        public string RemoteBucket { get; set; } = "";

        public string RemoteAccessKey { get; set; } = "";

        public string RemoteSecret { get; set; } = "";

        public string LocalUrl { get; set; } = "";

        public string LocalBucket { get; set; } = "";

        public string LocalAccessKey { get; set; } = "";

        public string LocalSecret { get; set; } = "";

        public string WatermarkSvgPath { get; set; } = "";
    }

    static AppConfig ParseArgs(string[] args)
    {
        return new AppConfig
        {
            RemoteUrl = Get(args, "--remoteUrl"),
            RemoteBucket = Get(args, "--remoteBucket"),
            RemoteAccessKey = Get(args, "--remoteKey"),
            RemoteSecret = Get(args, "--remoteSecret"),

            LocalUrl = Get(args, "--localUrl"),
            LocalBucket = Get(args, "--localBucket"),
            LocalAccessKey = Get(args, "--localKey"),
            LocalSecret = Get(args, "--localSecret"),

            WatermarkSvgPath = Get(args, "--watermarkSvg")
        };
    }

    static string Get(string[] args, string key)
    {
        var index = Array.IndexOf(args, key);

        return (index >= 0 && index + 1 < args.Length)
            ? args[index + 1]
            : "";
    }
}