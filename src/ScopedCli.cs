using System;
using System.IO;
using System.Linq;

namespace CodexLink
{
    internal static class ScopedCli
    {
        public static string Prepare(string root)
        {
            byte[] expected;
            using (var embedded = typeof(ScopedCli).Assembly.GetManifestResourceStream("CodexLink.Cli.exe"))
            {
                if (embedded == null) throw new FileNotFoundException("发行文件缺少专用 Codex CLI 组件。");
                using (var copy = new MemoryStream()) { embedded.CopyTo(copy); expected = copy.ToArray(); }
            }
            string directory = Directory.CreateDirectory(Path.Combine(root, "app-server")).FullName;
            string path = Path.Combine(directory, "CodexLink.Cli.exe");
            if (File.Exists(path) && new FileInfo(path).Length == expected.Length &&
                File.ReadAllBytes(path).SequenceEqual(expected)) return path;
            string next = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(next, expected);
                if (File.Exists(path)) File.Replace(next, path, null);
                else File.Move(next, path);
                return path;
            }
            finally { if (File.Exists(next)) File.Delete(next); }
        }
    }
}
