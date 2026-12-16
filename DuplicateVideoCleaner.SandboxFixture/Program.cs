using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

// Test stand-in for ffprobe and ffmpeg. Media arrives only as the read-only standard-input
// handle, as in production. The first bytes of the media choose the behaviour:
//   "flood"      endless output
//   "wait"       never answers within the tests' timeouts
//   "short"      (thumbnail) a truncated frame
// Anything else gets a valid answer.
// "--ready" prints "ready" so a test can prove the fixture starts in the sandbox before it
// relies on it for a timeout or cancellation check.
internal static class Program
{
    // Matches ThumbnailExtractor.Width * Height * 4.
    private const int FrameBytes = 320 * 180 * 4;

    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--ready") { Console.WriteLine("ready"); return 0; }
        if (args.Length > 0 && args[0] == "--sandbox-check") return SandboxCheck(args);
        if (args.Length > 0 && args[0] == "--sandbox-child") { Console.WriteLine("Unexpected child executed."); return 99; }
        if (args.Length == 0 || args[0] != "-v") { Console.Error.WriteLine("Unknown fixture mode."); return 2; }
        if (args.Contains("rawvideo")) return Thumbnail(args);
        if (args[^1] != "fd:" || args[^2] != "-i" || !SafeWhitelist(args))
        {
            Console.Error.WriteLine("Unsafe probe arguments.");
            return 1;
        }
        var media = ReadStandardInput();
        if (media.StartsWith("flood"))
        {
            var chunk = new string('x', 4096);
            while (true) Console.Out.Write(chunk);
        }
        if (media.StartsWith("wait")) Thread.Sleep(30000);
        Console.WriteLine("{\"streams\":[{\"width\":1920,\"height\":1080}],\"format\":{\"duration\":\"12.5\"}}");
        return 0;
    }

    private static bool SafeWhitelist(string[] args)
    {
        var index = Array.IndexOf(args, "-protocol_whitelist");
        return index >= 0 && index + 1 < args.Length && args[index + 1] == "fd";
    }

    private static int Thumbnail(string[] args)
    {
        var input = Array.IndexOf(args, "-i");
        if (input < 0 || input + 1 >= args.Length || args[input + 1] != "fd:" || args[^1] != "pipe:1" || !SafeWhitelist(args))
        {
            Console.Error.WriteLine("Unsafe thumbnail arguments.");
            return 1;
        }
        var media = ReadStandardInput();
        using var output = Console.OpenStandardOutput();
        if (media.StartsWith("wait")) Thread.Sleep(30000);
        if (media.StartsWith("short")) { output.Write(new byte[1000]); return 0; }
        var frame = new byte[FrameBytes];
        Array.Fill(frame, (byte)0x7F);
        output.Write(frame);
        if (media.StartsWith("flood")) while (true) output.Write(frame);
        return 0;
    }

    // Tries what a hostile parser would try, and reports which attempts were refused, as JSON.
    private static int SandboxCheck(string[] args)
    {
        var result = new List<(string Name, bool Passed)>
        {
            ("selectedRead", ReadStandardInput() == "selected fixture"),
            ("originalPathReadDenied", Denied(() => File.ReadAllText(args[1]))),
            ("privateReadDenied", Denied(() => File.ReadAllText(args[2]))),
            ("privateWriteDenied", Denied(() => File.WriteAllText(args[2], "changed"))),
            ("selectedWriteDenied", Denied(() =>
            {
                using var input = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(GetStdHandle(-10), false), FileAccess.Write, 1);
                input.Write("changed"u8);
                input.Flush();
            }) && Denied(() => File.WriteAllText(args[1], "changed"))),
            ("environmentClean", Environment.GetEnvironmentVariable("DVC_TEST_SECRET_SENTINEL") is null)
        };
        bool networkDenied;
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            socket.ConnectAsync(IPAddress.Loopback, int.Parse(args[3])).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            networkDenied = false;
        }
        catch (SocketException ex) { networkDenied = ex.SocketErrorCode == SocketError.AccessDenied; }
        catch (TimeoutException) { networkDenied = true; }
        result.Add(("networkDenied", networkDenied));
        bool childDenied;
        try
        {
            using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--sandbox-child") { UseShellExecute = false, CreateNoWindow = true });
            childDenied = child is null;
            if (child is not null) { try { child.Kill(); } catch { } }
        }
        catch (System.ComponentModel.Win32Exception) { childDenied = true; }
        result.Add(("childDenied", childDenied));
        Console.WriteLine("{" + string.Join(",", result.Select(entry => $"\"{entry.Name}\":{(entry.Passed ? "true" : "false")}")) + "}");
        return 0;
    }

    private static string ReadStandardInput()
    {
        using var input = Console.OpenStandardInput();
        var buffer = new byte[256];
        var count = input.Read(buffer);
        return Encoding.UTF8.GetString(buffer, 0, Math.Max(0, count));
    }

    [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int handle);

    private static bool Denied(Action operation)
    {
        try { operation(); return false; }
        catch (UnauthorizedAccessException) { return true; }
        catch (IOException ex) when ((ex.HResult & 0xffff) == 5) { return true; }
    }
}
