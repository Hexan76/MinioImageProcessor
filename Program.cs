using Minio;
using Minio.DataModel.Args;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Processing;
using SkiaSharp;
using Svg.Skia;
using System.Diagnostics;
using ImageSharpImage = SixLabors.ImageSharp.Image;

internal class Program
{
    static int processed = 0;
    static int uploaded = 0;
    static int skipped = 0;

    private static async Task Main(string[] args)
    {
        Debugger.Launch();
        var config = ParseArgs(args);

        var remoteClient = new MinioClient()
            .WithEndpoint(config.RemoteUrl)
            .WithCredentials(config.RemoteAccessKey, config.RemoteSecret)
            .WithSSL()
            .Build();

        var localClient = new MinioClient()
            .WithEndpoint(config.LocalUrl)
            .WithCredentials(config.LocalAccessKey, config.LocalSecret)
            .Build();

        var observable = remoteClient.ListObjectsEnumAsync(new ListObjectsArgs()
            .WithBucket(config.RemoteBucket)
            .WithRecursive(true));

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
                Console.WriteLine($"ERROR {key}: {ex.Message}");
            }
        }

        Console.WriteLine("========== DONE ==========");
        Console.WriteLine($"Processed: {processed}");
        Console.WriteLine($"Uploaded: {uploaded}");
        Console.WriteLine($"Skipped: {skipped}");
    }

    // ================= CORE =================

    static async Task Process(
        IMinioClient remote,
        IMinioClient local,
        AppConfig cfg,
        string key)
    {
        Console.WriteLine($"Processing: {key}");

        using var ms = new MemoryStream();

        await remote.GetObjectAsync(new GetObjectArgs()
            .WithBucket(cfg.RemoteBucket)
            .WithObject(key)
            .WithCallbackStream(s => s.CopyTo(ms)));

        ms.Position = 0;

        using var image = await Image.LoadAsync(ms);

        using var watermark = image.Clone(c => { });
        using var thumb = image.Clone(c => { });

        // watermark
        ApplySvgWatermark(watermark, cfg.WatermarkSvgPath);

        await Upload(local, cfg.LocalBucket, BuildKey(key, "watermark"), watermark);

        // thumbnail
        thumb.Mutate(x => x.Resize(300, 0));
        await Upload(local, cfg.LocalBucket, BuildKey(key, "thumbnail"), thumb);
    }

    // ================= SVG WATERMARK =================

    static void ApplySvgWatermark(Image image, string svgPath)
    {
        if (!File.Exists(svgPath))
            return;

        using var svg = LoadSvgAsImage(svgPath);

        var wmWidth = svg.Width > 0 ? svg.Width : image.Width / 4;
        var wmHeight = svg.Height > 0 ? svg.Height : image.Height / 4;

        var position = new Point(
            (image.Width - wmWidth) / 2,
            (image.Height - wmHeight) / 2
        );

        image.Mutate(ctx =>
        {
            ctx.DrawImage(svg, position, 0.5f);
        });
    }

    static ImageSharpImage LoadSvgAsImage(string path)
    {
        var svg = new SKSvg();
        svg.Load(path);

        var picture = svg.Picture;
        var bounds = picture.CullRect;

        var width = (int)bounds.Width;
        var height = (int)bounds.Height;

        using var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);

        canvas.Clear(SKColors.Transparent);
        canvas.DrawPicture(picture);
        canvas.Flush();

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);

        return ImageSharpImage.Load(data.AsStream());
    }
    // ================= UPLOAD =================

    static async Task Upload(IMinioClient client, string bucket, string key, Image img)
    {
        using var ms = new MemoryStream();

        await img.SaveAsJpegAsync(ms);
        ms.Position = 0;

        await client.PutObjectAsync(new PutObjectArgs()
            .WithBucket(bucket)
            .WithObject(key)
            .WithStreamData(ms)
            .WithObjectSize(ms.Length)
            .WithContentType("image/jpeg"));
    }

    // ================= IMAGE SUPPORT =================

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

        return string.IsNullOrEmpty(dir)
            ? $"{name}_{suffix}{ext}"
            : $"{dir}/{name}_{suffix}{ext}";
    }

    // ================= CONFIG =================

    class AppConfig
    {
        public string RemoteUrl { get; set; }
        public string RemoteBucket { get; set; }
        public string RemoteAccessKey { get; set; }
        public string RemoteSecret { get; set; }

        public string LocalUrl { get; set; }
        public string LocalBucket { get; set; }
        public string LocalAccessKey { get; set; }
        public string LocalSecret { get; set; }

        public string WatermarkSvgPath { get; set; }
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