using ThumbWarm.Core;
namespace PathCheck;
internal static class P
{
    [STAThread]
    private static void Main(string[] a)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        var root = @"C:/Windows/ImmersiveControlPanel/Images";
        var files = WarmEngine.EnumerateFiles(root, CancellationToken.None);
        Console.WriteLine($"root = [{root}]");
        Console.WriteLine($"count = {files.Count}");
        for (int i = 0; i < Math.Min(3, files.Count); i++)
        {
            var f = files[i];
            Console.WriteLine($"  [{f}]");
            Console.WriteLine($"    含正斜杠: {f.Contains('/')}");
            var bmp = ShellThumbnail.GetThumbnail(f, 256);
            Console.WriteLine($"    GetThumbnail: {(bmp != null ? "成功" : "失败")}");
        }
    }
}
