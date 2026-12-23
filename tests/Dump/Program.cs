using BetterRPF7.Core;
using BetterRPF7.Core.Console;
using BetterRPF7.Core.Crypto;
using BetterRPF7.Core.Model;

var dir = args[0];
KeyStore.LoadFromFile(GamePlatform.Xbox360, Path.Combine(dir, "key_xbox360.dat"));
KeyStore.LoadFromFile(GamePlatform.PS3, Path.Combine(dir, "key_ps3.dat"));
var outDir = args.Length > 2 ? args[2] : null;
using var a = new ConsoleRpfArchive(args[1]);
Console.WriteLine($"{a.Platform} entries={a.EntryCount} tableEncrypted={a.TableEncrypted}");
void Walk(RpfNode n, int d)
{
    Console.WriteLine($"{new string(' ', d * 2)}{n.Name}  [{n.Kind}] size={n.Size} stored={n.CompressedSize} comp={n.IsCompressed} enc={n.IsEncrypted} off=0x{n.Offset:X}" +
        (n.Kind == RpfNodeKind.Resource ? $" ver={n.ResourceVersion} sys=0x{n.SystemFlags:X8} gfx=0x{n.GraphicsFlags:X8}" : ""));
    foreach (var c in n.Children) Walk(c, d + 1);
}
Walk(a.Root, 0);
if (outDir != null)
{
    Directory.CreateDirectory(outDir);
    foreach (var n in a.Root.Descendants().Where(x => !x.IsDirectoryLike))
    {
        try { var d = n.Archive!.Extract(n); File.WriteAllBytes(Path.Combine(outDir, n.Name), d); Console.WriteLine($"OK   {n.Name} -> {d.Length}"); }
        catch (Exception ex) { Console.WriteLine($"FAIL {n.Name}: {ex.GetType().Name}: {ex.Message}"); }
    }
}
