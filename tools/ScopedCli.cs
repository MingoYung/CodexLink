using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

internal static class ScopedCli
{
    static int Main(string[] arguments)
    {
        try
        {
            string executable = Environment.GetEnvironmentVariable("CODEXLINK_TARGET_CLI") ?? "";
            if (!Path.IsPathRooted(executable) || !File.Exists(executable) ||
                !String.Equals(Path.GetFileName(executable), "codex.exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The scoped Codex App Server needs its bundled codex.exe.");
            var processInfo = new ProcessStartInfo(executable,
                "--disable respect_system_proxy --disable system_proxy_fallback " + String.Join(" ", arguments.Select(Quote))) {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            using (var process = Process.Start(processInfo))
            {
                var input = ForwardInput(Console.OpenStandardInput(), process.StandardInput.BaseStream);
                var output = Forward(process.StandardOutput.BaseStream, Console.OpenStandardOutput());
                var error = Forward(process.StandardError.BaseStream, Console.OpenStandardError());
                process.WaitForExit();
                Task.WaitAll(output, error);
                GC.KeepAlive(input);
                return process.ExitCode;
            }
        }
        catch (Exception)
        {
            Console.Error.WriteLine("CodexLink could not run its scoped App Server.");
            return 1;
        }
    }

    static async Task ForwardInput(Stream source, Stream destination)
    {
        using (destination)
        {
            try { await Forward(source, destination).ConfigureAwait(false); }
            catch (ObjectDisposedException) { }
        }
    }

    static async Task Forward(Stream source, Stream destination)
    {
        byte[] buffer = new byte[16384];
        try
        {
            int count;
            while ((count = await source.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) != 0)
            {
                await destination.WriteAsync(buffer, 0, count).ConfigureAwait(false);
                await destination.FlushAsync().ConfigureAwait(false);
            }
        }
        catch (IOException) { }
    }

    static string Quote(string argument)
    {
        return "\"" + Regex.Replace(argument, @"(\\*)""|\\+$", m => m.Value.EndsWith("\"")
            ? new string('\\', m.Groups[1].Length * 2 + 1) + "\""
            : m.Value + m.Value) + "\"";
    }
}
