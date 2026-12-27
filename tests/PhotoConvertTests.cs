using System.Text;
using System.Text.Json.Nodes;
using MediaHub.Http;
using MediaHub.Media;
using Microsoft.AspNetCore.Http;

namespace MediaHub.Tests;

/// <summary>Les photos envoyées : reconnues, recadrées, converties. De faux ffmpeg notent leur commande ; les valeurs attendues sont celles du hub Python.</summary>
public sealed class PhotoConvertTests : IDisposable
{
    private const string BadBox = "recadrage attendu : x,y,largeur,hauteur";
    private const string OutBox = "le recadrage sort de l'image";
    private const int Limit = 10 * 1024 * 1024;

    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0];

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, true);

    // ---- reconnaître

    [Theory]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF }, ".jpg")]
    [InlineData(new byte[] { 0xFF, 0xD8 }, null)]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, ".png")]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A }, null)]
    [InlineData(new byte[] { 0x52, 0x49, 0x46, 0x46, 1, 2, 3, 4, 0x57, 0x45, 0x42, 0x50 }, ".webp")]
    [InlineData(new byte[] { 0x52, 0x49, 0x46, 0x46, 1, 2, 3, 4, 0x57, 0x45, 0x42 }, null)]
    [InlineData(new byte[] { 0x52, 0x49, 0x46, 0x46, 1, 2, 3, 4, 0x57, 0x41, 0x56, 0x45 }, null)]
    [InlineData(new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61 }, null)]
    [InlineData(new byte[0], null)]
    public void AnImageIsKnownByItsFirstBytes(byte[] data, string? expected) => Assert.Equal(expected, PhotoConvert.Extension(data));

    [Fact]
    public async Task AnImageOfTenMegabytesIsAccepted()
    {
        (byte[] data, string extension) = await PhotoConvert.ReadAsync(Request([.. Jpeg, .. new byte[Limit - Jpeg.Length]]));

        Assert.Equal((Limit, ".jpg"), (data.Length, extension));
    }

    /// <summary>La taille annoncée suffit à refuser ; sans elle, on compte.</summary>
    [Theory]
    [InlineData(Limit + 1, true, 413, "fichier trop gros (au plus 10 Mo)")]
    [InlineData(Limit + 1, false, 413, "fichier trop gros (au plus 10 Mo)")]
    [InlineData(20, true, 415, "ce n'est pas une image JPEG, PNG ou WebP")]
    [InlineData(0, true, 415, "ce n'est pas une image JPEG, PNG ou WebP")]
    public async Task AnotherBodyIsRefused(int size, bool announced, int status, string message) => Assert.Equal((status, message), await RefusedAsync(() => PhotoConvert.ReadAsync(Request(new byte[size], announced))));

    // ---- recadrer

    [Theory]
    [InlineData("0,0,1,1", 0, 0, 1, 1)]
    [InlineData("0.1, 0.2 ,0.5,0.25", 0.1, 0.2, 0.5, 0.25)]
    [InlineData("0.5,0.5,0.50005,0.5", 0.5, 0.5, 0.50005, 0.5)]
    [InlineData("0.5,0.5,0.5,0.50005", 0.5, 0.5, 0.5, 0.50005)]
    [InlineData("1e-5,0,.5,1", 1e-5, 0, 0.5, 1)]
    public void AFrameIsFourFractions(string text, double x, double y, double width, double height) => Assert.Equal(new CropBox(x, y, width, height), PhotoConvert.Box(text));

    [Theory]
    [InlineData("0.5,0,0.51,1", OutBox)]
    [InlineData("0,0.5,1,0.51", OutBox)]
    [InlineData("-0.1,0,1,1", OutBox)]
    [InlineData("0,-0.1,1,1", OutBox)]
    [InlineData("1,0,0.00001,1", OutBox)]
    [InlineData("0,1,1,0.00001", OutBox)]
    [InlineData("0,0,0,1", OutBox)]
    [InlineData("0,0,1,0", OutBox)]
    [InlineData("0,0,1.00001,1", OutBox)]
    [InlineData("0,0,1,1.00001", OutBox)]
    [InlineData("nan,0,1,1", OutBox)]
    [InlineData("0,0,1", BadBox)]
    [InlineData("0,0,1,1,1", BadBox)]
    [InlineData("a,0,1,1", BadBox)]
    [InlineData("0,0,,1", BadBox)]
    [InlineData("", BadBox)]
    public void AFrameStaysInsideTheImage(string text, string message)
    {
        HttpError refused = Assert.Throws<HttpError>(() => PhotoConvert.Box(text));

        Assert.Equal((400, message), (refused.Status, refused.Message));
    }

    [Fact]
    public void AFrameComesFromTheAddressOrTheBody()
    {
        Assert.Null(PhotoConvert.OfQuery(Query("")));
        Assert.Equal(new CropBox(0, 0.5, 1, 0.5), PhotoConvert.OfQuery(Query("0,0.5,1,0.5")));
        Assert.Equal(new CropBox(0, 0.5, 1, 0.25), PhotoConvert.OfBody(Body("""{"h": "0.25", "w": 1, "y": 0.5, "x": 0}""")));
        Assert.Equal(BadBox, Assert.Throws<HttpError>(() => PhotoConvert.OfBody(Body("""{"x": 0, "y": 0, "w": 1}"""))).Message);
        Assert.Equal(BadBox, Assert.Throws<HttpError>(() => PhotoConvert.OfBody(Body("""{"x": 0, "y": null, "w": 1, "h": 1}"""))).Message);

        static QueryValues Query(string crop) => new(new QueryCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues> { ["crop"] = crop }));
        static RequestBody Body(string json) => new(JsonNode.Parse(json)!.AsObject());
    }

    // ---- convertir

    [Fact]
    public async Task APhotoBecomesWebp()
    {
        string ffmpeg = Tool("converti");

        Assert.Equal(("converti", ".webp"), Text(await PhotoConvert.ForPhotoAsync(Config(ffmpeg), Jpeg, null, Cancel)));
        Assert.Equal("-v error -nostdin -i pipe:0 -vf scale='min(1280,iw)':'min(1280,ih)':force_original_aspect_ratio=decrease -frames:v 1 -c:v libwebp -q:v 85 -f webp pipe:1", Asked());

        await PhotoConvert.ForPhotoAsync(Config(ffmpeg), Jpeg, new CropBox(0, 1e-5, 0.5, 1), Cancel);
        Assert.Contains("-vf crop=iw*0.5:ih*1.0:iw*0.0:ih*1e-05,scale='min(1280,iw)'", Asked());
    }

    [Fact]
    public async Task WithoutFfmpegAPhotoIsKeptAsItIs()
    {
        (byte[] data, string extension) = await PhotoConvert.ForPhotoAsync(Config(""), Jpeg, null, Cancel);
        Assert.Equal((Jpeg, ".jpg"), (data, extension));

        Assert.Equal((501, "ni Pillow ni ffmpeg : pas de recadrage possible"), await RefusedAsync(() => PhotoConvert.ForPhotoAsync(Config(""), Jpeg, new CropBox(0, 0, 1, 1), Cancel)));
        Assert.Equal((501, "ni Pillow ni ffmpeg : pas de conversion en JPEG possible"), await RefusedAsync(() => PhotoConvert.ToJpegAsync("", Jpeg, Cancel)));
    }

    [Fact]
    public async Task APosterBecomesJpeg()
    {
        Assert.Equal("jpeg", Encoding.UTF8.GetString(await PhotoConvert.ToJpegAsync(Tool("jpeg"), Jpeg, Cancel)));
        Assert.Equal("-v error -nostdin -i pipe:0 -frames:v 1 -q:v 2 -f mjpeg pipe:1", Asked());
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("du texte", 1)]
    public async Task AnUnreadableImageIsRefused(string output, int code) => Assert.Equal((415, "image illisible"), await RefusedAsync(() => PhotoConvert.ToJpegAsync(Tool(output, code), Jpeg, Cancel)));

    [Fact]
    public async Task AToolThatDoesNotStartIsSaid()
    {
        (int status, string message) = await RefusedAsync(() => PhotoConvert.ToJpegAsync(Path.Combine(_folder, "absent"), Jpeg, Cancel));

        Assert.Equal(415, status);
        Assert.StartsWith("ffmpeg n'a pas répondu (", message);
    }

    [Theory]
    [InlineData(0.5, "0.5")]
    [InlineData(1, "1.0")]
    [InlineData(1e-5, "1e-05")]
    [InlineData(1e-10, "1e-10")]
    [InlineData(0.0001, "0.0001")]
    [InlineData(1.0 / 3, "0.3333333333333333")]
    [InlineData(1.5e-7, "1.5e-07")]
    [InlineData(123456789, "123456789.0")]
    [InlineData(1e22, "1e+22")]
    [InlineData(-2.5, "-2.5")]
    public void NumbersAreWrittenLikePython(double value, string expected) => Assert.Equal(expected, PhotoConvert.Repr(value));

    // ---- outils

    private HubConfig Config(string ffmpeg) => new([], _folder, System.Net.IPAddress.Loopback, 0, false) { Ffmpeg = ffmpeg };

    private static (string Data, string Extension) Text((byte[] Data, string Extension) photo) => (Encoding.UTF8.GetString(photo.Data), photo.Extension);

    private static DefaultHttpContext Request(byte[] body, bool announced = true)
    {
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(body);
        context.Request.ContentLength = announced ? body.Length : null;

        return context;
    }

    private static async Task<(int Status, string Message)> RefusedAsync(Func<Task> work)
    {
        HttpError refused = await Assert.ThrowsAsync<HttpError>(work);

        return (refused.Status, refused.Message);
    }

    private string Asked() => FakeTool.Asked(_folder).Last();

    private string Tool(string output, int code = 0) => FakeTool.Write(_folder, Encoding.UTF8.GetBytes(output), code);
}

/// <summary>Un faux ffmpeg : il note ce qu'on lui demande, écrit ces octets et rend ce code.</summary>
internal static class FakeTool
{
    public static string Write(string folder, byte[] output, int code = 0)
    {
        string tool = Path.Combine(folder, OperatingSystem.IsWindows() ? "outil.cmd" : "outil");
        File.WriteAllBytes(Path.Combine(folder, "outil.sortie"), output);

        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(tool, $"@echo off\r\necho %*>>\"%~dp0outil.demandes\"\r\ntype \"%~dp0outil.sortie\"\r\nexit /b {code}\r\n");

            return tool;
        }

        File.WriteAllText(tool, $"#!/bin/sh\nd=$(dirname \"$0\")\necho \"$@\" >> \"$d/outil.demandes\"\ncat \"$d/outil.sortie\"\nexit {code}\n");
        File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        return tool;
    }

    /// <summary>Les commandes reçues, sans les guillemets que Windows ajoute.</summary>
    public static string[] Asked(string folder) => File.Exists(Path.Combine(folder, "outil.demandes")) ? [.. File.ReadAllLines(Path.Combine(folder, "outil.demandes")).Select(x => x.Replace("\"", "").Trim())] : [];
}
