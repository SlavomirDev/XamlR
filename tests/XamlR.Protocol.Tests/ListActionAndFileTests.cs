using XamlR.Protocol.Actions;
using XamlR.Protocol.Files;

namespace XamlR.Protocol.Tests;

public class ListActionAndFileTests
{
    private static readonly Dictionary<string, object?> Bag = new() { ["t"] = "Tea", ["i"] = 2, ["x"] = 1 };

    private static LocalListAction Ok(string action, string? parameter)
    {
        Assert.True(LocalListAction.TryParse(action, parameter, out var parsed, out var error), error);
        Assert.Null(error);
        return parsed!;
    }

    [Fact]
    public void Add()
    {
        var a = Ok("local.add", "items=obj('title', Values.t, 'qty', 1)");
        Assert.Equal((LocalListOperation.Add, "items"), (a.Operation, a.Key));
        var item = Assert.IsType<Dictionary<string, object?>>(a.Value!.Evaluate(Bag));
        Assert.Equal("Tea", item["title"]);
        Assert.Null(a.Index);
        Assert.False(a.TargetsCurrentItem);

        Assert.Equal(true, Ok("local.add", " items = Values.x == 1 ").Value!.Evaluate(Bag));
        Assert.Equal("k:list", Ok("local.add", "k:list=1").Key);
        Assert.Equal("a=b", Ok("local.add", "items='a=b'").Value!.Evaluate(Bag));
        Assert.Equal(false, Ok("local.add", "items=Values.x != 1").Value!.Evaluate(Bag));
        Assert.Equal(true, Ok("local.add", "items=Values.x <= 1 and Values.x >= 1").Value!.Evaluate(Bag));
        Assert.Equal("it's", Ok("local.add", "items='it\\'s'").Value!.Evaluate(Bag));
    }

    [Fact]
    public void Insert()
    {
        var a = Ok("local.insert", "items,0=Values.t");
        Assert.Equal((LocalListOperation.Insert, "items"), (a.Operation, a.Key));
        Assert.Equal(0m, a.Index!.Evaluate(Bag));
        Assert.Equal("Tea", a.Value!.Evaluate(Bag));

        var withContext = Ok("local.insert", "items,index+1=item");
        Assert.True(withContext.Index!.UsesItem);
        Assert.Equal(5m, withContext.Index.Evaluate(Bag, null, 4));

        Assert.Equal(1m, Ok("local.insert", "items,max(0, Values.i - 1)=obj('a', 1, 'b', 2)").Index!.Evaluate(Bag));
        Assert.Equal(true, Ok("local.insert", "items,Values.i>=1=2").Index!.Evaluate(Bag));
        Assert.Equal("x=y", Ok("local.insert", "items,'x=y'=1").Index!.Evaluate(Bag));
    }

    [Fact]
    public void RemoveMoveClear()
    {
        var current = Ok("local.remove", "items");
        Assert.True(current.TargetsCurrentItem);
        Assert.Null(current.Index);

        var byIndex = Ok("local.remove", "items, Values.i");
        Assert.False(byIndex.TargetsCurrentItem);
        Assert.Equal(2m, byIndex.Index!.Evaluate(Bag));

        var delta = Ok("local.move", "items,-1");
        Assert.True(delta.TargetsCurrentItem);
        Assert.Equal(-1m, delta.Delta!.Evaluate(Bag));
        Assert.Null(delta.To);

        var fromTo = Ok("local.move", "items,0,max(1, 2)");
        Assert.False(fromTo.TargetsCurrentItem);
        Assert.Equal((0m, 2m), ((decimal)fromTo.Index!.Evaluate(Bag)!, (decimal)fromTo.To!.Evaluate(Bag)!));
        Assert.Null(fromTo.Delta);

        var clear = Ok("local.clear", " items ");
        Assert.Equal((LocalListOperation.Clear, "items"), (clear.Operation, clear.Key));
    }

    [Theory]
    [InlineData("local.add", "items")]
    [InlineData("local.add", "items=")]
    [InlineData("local.add", "=1")]
    [InlineData("local.add", "a.b=1")]
    [InlineData("local.add", "items==1")]
    [InlineData("local.add", "items=1 +")]
    [InlineData("local.add", "items='abc")]
    [InlineData("local.add", "items=System.IO.File")]
    [InlineData("local.add", null)]
    [InlineData("local.insert", "items=1")]
    [InlineData("local.insert", "items,1,2=3")]
    [InlineData("local.insert", "items,=3")]
    [InlineData("local.insert", "items,0=")]
    [InlineData("local.remove", "")]
    [InlineData("local.remove", null)]
    [InlineData("local.remove", "items,1,2")]
    [InlineData("local.remove", "items,")]
    [InlineData("local.remove", "it ems")]
    [InlineData("local.move", "items")]
    [InlineData("local.move", "items,1,2,3")]
    [InlineData("local.move", "items,1 +")]
    [InlineData("local.clear", "items,1")]
    [InlineData("local.clear", "")]
    [InlineData("local.set", "a=1")]
    [InlineData("device.pickFile", "a")]
    public void Invalid(string action, string? parameter)
    {
        Assert.False(LocalListAction.TryParse(action, parameter, out var parsed, out var error));
        Assert.Null(parsed);
        Assert.False(string.IsNullOrEmpty(error));
        Assert.Throws<FormatException>(() => LocalListAction.Parse(action, parameter));
    }

    [Theory]
    [InlineData(3, true, 3)]
    [InlineData("4", true, 4)]
    [InlineData("-2", true, -2)]
    [InlineData(null, false, 0)]
    [InlineData(true, false, 0)]
    [InlineData("x", false, 0)]
    [InlineData(3.5, false, 0)]
    [InlineData(1e10, false, 0)]
    [InlineData(-1e10, false, 0)]
    public void TryGetIndex(object? value, bool ok, int expected)
    {
        Assert.Equal(ok, LocalListAction.TryGetIndex(value, out var index));
        Assert.Equal(expected, index);
    }

    [Fact]
    public void Catalogue()
    {
        Assert.Equal(["local.add", "local.insert", "local.remove", "local.move", "local.clear"], LocalListAction.ActionNames);
        Assert.True(LocalListAction.IsListAction("local.move"));
        Assert.False(LocalListAction.IsListAction("local.set"));
        Assert.False(LocalListAction.IsListAction(null));
        Assert.True(LocalListAction.IsValidKey("a:b$"));
        Assert.False(LocalListAction.IsValidKey("a.b"));
        Assert.False(LocalListAction.IsValidKey(null));
        Assert.Equal("local.add", XamlRConstants.Actions.LocalAdd);
        Assert.Equal("local.insert", XamlRConstants.Actions.LocalInsert);
        Assert.Equal("local.remove", XamlRConstants.Actions.LocalRemove);
        Assert.Equal("local.move", XamlRConstants.Actions.LocalMove);
        Assert.Equal("local.clear", XamlRConstants.Actions.LocalClear);
        Assert.Equal("device.pickFile", XamlRConstants.Actions.DevicePickFile);
        Assert.Equal("upload", XamlRConstants.UploadPath);
        Assert.Equal("key", XamlRConstants.UploadKeyQueryKey);
        Assert.Equal("handler", XamlRConstants.UploadHandlerQueryKey);
    }

    private static FilePickOptions File(string parameter)
    {
        Assert.True(FilePickOptions.TryParse(parameter, out var options, out var error), error);
        return options!;
    }

    [Fact]
    public void FilePick_Defaults()
    {
        var o = File("avatar");
        Assert.Equal("avatar", o.Key);
        Assert.Empty(o.Types);
        Assert.Equal(FilePickOptions.DefaultMaxSizeBytes, o.MaxSizeBytes);
        Assert.Equal(1, o.MaxCount);
        Assert.Null(o.UploadHandler);
        Assert.Equal(FilePickSource.Files, o.Source);
        Assert.Equal(o.Key, File(" avatar? ").Key);
    }

    [Fact]
    public void FilePick_AllOptions()
    {
        var o = File("docs?types=image/*,.PDF, application/pdf,.pdf&maxSize=5MB&maxCount=3&upload=docs.upload&source=Gallery");
        Assert.Equal(["image/*", ".pdf", "application/pdf"], o.Types);
        Assert.Equal(5L * 1024 * 1024, o.MaxSizeBytes);
        Assert.Equal(3, o.MaxCount);
        Assert.Equal("docs.upload", o.UploadHandler);
        Assert.Equal(FilePickSource.Gallery, o.Source);

        Assert.Equal(["image/*"], File("f?types=image%2F*").Types);
        Assert.Equal(1024L, File("f?MAXSIZE=1KB").MaxSizeBytes);
        Assert.Equal(FilePickSource.Camera, File("p?source=camera").Source);
        Assert.Equal(["*/*"], File("f?types=*/*").Types);
        Assert.Equal(50, File("f?maxCount=50").MaxCount);
        Assert.Equal(new string('a', 128), File("f?upload=" + new string('a', 128)).UploadHandler);
    }

    [Theory]
    [InlineData("500", 500)]
    [InlineData("500B", 500)]
    [InlineData("500 b", 500)]
    [InlineData("200KB", 204800)]
    [InlineData("1.5MB", 1572864)]
    [InlineData("5 mb", 5242880)]
    [InlineData("0.5KB", 512)]
    [InlineData("1024MB", 1073741824)]
    public void Size_Valid(string text, long bytes)
    {
        Assert.True(FilePickOptions.TryParseSize(text, out var parsed));
        Assert.Equal(bytes, parsed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("0KB")]
    [InlineData("0.0001B")]
    [InlineData("-1MB")]
    [InlineData("5GB")]
    [InlineData("5TB")]
    [InlineData("99999999999TB")]
    [InlineData("999999999999999MB")]
    [InlineData("9999999999999999")]
    [InlineData("1025MB")]
    [InlineData("1e3")]
    [InlineData("MB")]
    [InlineData("5MBB")]
    [InlineData("1.1234567MB")]
    [InlineData("1,5MB")]
    [InlineData("0x10")]
    public void Size_Invalid(string? text)
    {
        Assert.False(FilePickOptions.TryParseSize(text, out var bytes));
        Assert.Equal(0, bytes);
        Assert.False(FilePickOptions.TryParse("f?maxSize=" + text, out _, out _));
    }

    [Theory]
    [InlineData("a.b?types=.pdf")]
    [InlineData("?types=.pdf")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("a b")]
    [InlineData("f?types=")]
    [InlineData("f?types=,,")]
    [InlineData("f?types=..")]
    [InlineData("f?types=.")]
    [InlineData("f?types=.exe.")]
    [InlineData("f?types=image")]
    [InlineData("f?types=/png")]
    [InlineData("f?types=*/png")]
    [InlineData("f?types=image/**")]
    [InlineData("f?types=image/png/x")]
    [InlineData("f?types=<script>")]
    [InlineData("f?types=.pd f")]
    [InlineData("f?types=../etc")]
    [InlineData("f?types=.abcdefghijklmnopq")]
    [InlineData("f?types=image/png;charset=x")]
    [InlineData("f?maxCount=0")]
    [InlineData("f?maxCount=51")]
    [InlineData("f?maxCount=abc")]
    [InlineData("f?maxCount=-1")]
    [InlineData("f?maxCount=1.5")]
    [InlineData("f?maxCount=99999999999")]
    [InlineData("f?upload=a b")]
    [InlineData("f?upload=../x")]
    [InlineData("f?upload=")]
    [InlineData("f?upload=x?y")]
    [InlineData("f?upload=1x")]
    [InlineData("f?source=drive")]
    [InlineData("f?source=camera&maxCount=2")]
    [InlineData("f?foo=1")]
    [InlineData("f?maxCount=1&maxCount=2")]
    [InlineData("f?maxCount=1&MAXCOUNT=2")]
    [InlineData("f?types")]
    public void FilePick_Invalid(string? parameter)
    {
        Assert.False(FilePickOptions.TryParse(parameter, out var options, out var error));
        Assert.Null(options);
        Assert.False(string.IsNullOrEmpty(error));
        Assert.Throws<FormatException>(() => FilePickOptions.Parse(parameter));
    }

    [Fact]
    public void FilePick_TypeLimit()
    {
        var types = string.Join(",", Enumerable.Range(0, 32).Select(i => ".e" + i));
        Assert.Equal(32, File("f?types=" + types).Types.Count);
        Assert.False(FilePickOptions.TryParse("f?types=" + types + ",.e99", out _, out _));
        Assert.False(FilePickOptions.TryParse("f?upload=" + new string('a', 129), out _, out _));
    }

    [Theory]
    [InlineData("a.PNG", "image/png", 100, true)]
    [InlineData("photo", "IMAGE/JPEG; q=1", 100, true)]
    [InlineData("doc.pdf", null, 1, true)]
    [InlineData("doc.PDF.", null, 1, true)]
    [InlineData("doc.pdf  ", null, 1, true)]
    [InlineData("dir/sub/x.pdf", null, 1, true)]
    [InlineData("C:\\dir\\x.pdf", null, 1, true)]
    [InlineData("x.exe", "application/octet-stream", 1, false)]
    [InlineData("x.pdf.exe", null, 1, false)]
    [InlineData(".pdf", null, 1, false)]
    [InlineData("pdf", null, 1, false)]
    [InlineData("x.pdf/", null, 1, false)]
    [InlineData(null, null, 1, false)]
    [InlineData("x", "image", 1, false)]
    [InlineData("x", "imagex/png", 1, false)]
    [InlineData("x.png", "image/png", 5242881, false)]
    [InlineData("x.png", "image/png", -1, false)]
    [InlineData("x.png", "image/png", 5242880, true)]
    [InlineData("x.png", "image/png", 0, true)]
    public void FilePick_IsAllowed(string? name, string? contentType, long size, bool expected)
    {
        var o = File("f?types=image/*,.pdf&maxSize=5MB");
        Assert.Equal(expected, o.IsAllowed(name, contentType, size));
        Assert.Equal(expected, o.IsAllowed(name, contentType, size, out var reason));
        Assert.Equal(expected, reason is null);
    }

    [Fact]
    public void FilePick_TypeMatching()
    {
        var exact = File("f?types=image/png");
        Assert.True(exact.IsTypeAllowed("x", "image/png"));
        Assert.False(exact.IsTypeAllowed("x", "image/pngx"));
        Assert.False(exact.IsTypeAllowed("x.png", null));

        var any = File("f?types=*/*");
        Assert.True(any.IsTypeAllowed(null, null));
        Assert.True(File("f").IsTypeAllowed("anything.exe", null));

        // Content type is client-reported: a .exe claiming image/png passes the client check; the server sniffs bytes.
        Assert.True(File("f?types=image/*").IsTypeAllowed("x.exe", "image/png"));

        Assert.Contains("larger than 5 MB", File("f?maxSize=5MB").IsAllowed("a", null, 6L * 1024 * 1024, out var tooBig) ? string.Empty : tooBig!, StringComparison.Ordinal);
        Assert.Contains(".pdf", File("f?types=.pdf").IsAllowed("a.txt", null, 1, out var badType) ? string.Empty : badType!, StringComparison.Ordinal);
    }

    [Fact]
    public void FilePick_Helpers()
    {
        var o = File("f?maxSize=5MB");
        Assert.Equal(1024L * 1024, o.EffectiveMaxSize(1024 * 1024));
        Assert.Equal(0, o.EffectiveMaxSize(-5));
        Assert.Equal(o.MaxSizeBytes, o.EffectiveMaxSize(long.MaxValue));
        Assert.Equal("5 MB", FilePickOptions.FormatSize(5L * 1024 * 1024));
        Assert.Equal("200 KB", FilePickOptions.FormatSize(200 * 1024));
        Assert.Equal("1500 B", FilePickOptions.FormatSize(1500));
        Assert.Equal("17 B", FilePickOptions.FormatSize(17));
        Assert.Equal(["types", "maxSize", "maxCount", "upload", "source", "resize"], FilePickOptions.QueryKeys);
    }
}
