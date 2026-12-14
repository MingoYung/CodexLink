using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace CodexLink
{
    internal sealed class CodexProfile
    {
        public readonly string Home, Desktop;
        private readonly bool regular;

        private CodexProfile(string home, string desktop, bool regular)
        {
            Home = home;
            Desktop = desktop;
            this.regular = regular;
        }

        public static CodexProfile Resolve(string exe, string assistantRoot, bool regular)
        {
            return Resolve(exe, assistantRoot, regular,
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        }

        internal static CodexProfile Resolve(string exe, string assistantRoot, bool regular, string userDirectory, string roamingDirectory)
        {
            if (!regular) return new CodexProfile(Path.Combine(assistantRoot, "codex-home"),
                Path.Combine(assistantRoot, "desktop"), false);
            if (String.IsNullOrWhiteSpace(userDirectory) || String.IsNullOrWhiteSpace(roamingDirectory))
                throw new DirectoryNotFoundException("无法找到本机 Codex 的常用数据目录。");

            string desktop = Path.Combine(roamingDirectory, "Codex");
            string owlConfig = Path.Combine(Path.GetDirectoryName(exe), "resources", "owl-app.ini");
            if (File.Exists(owlConfig))
            {
                string text = File.ReadAllText(owlConfig);
                var name = Regex.Match(text, @"(?m)^\s*UserDataDirectoryName\s*=\s*([A-Za-z0-9_-]{1,64})[ \t]*\r?$");
                if (!name.Success) throw new InvalidDataException("无法识别这版 Codex 桌面档案的位置。");
                desktop = Path.Combine(desktop, "web", name.Groups[1].Value);
            }
            return new CodexProfile(Path.Combine(userDirectory, ".codex"), desktop, true);
        }

        public void Prepare()
        {
            Directory.CreateDirectory(Home);
            Directory.CreateDirectory(Desktop);
            if (regular) return;
            string config = Path.Combine(Home, "config.toml");
            if (!File.Exists(config))
                File.WriteAllText(config, "[features]\nrespect_system_proxy = false\nsystem_proxy_fallback = false\n", new UTF8Encoding(false));
        }
    }
}
