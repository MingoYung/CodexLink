using System;
using System.IO;
using System.Xml.Linq;

namespace CodexLink
{
    internal sealed class WindowPreferences
    {
        public readonly bool HideAfterLaunch;
        public readonly bool QuitWithApps;

        internal WindowPreferences(bool hideAfterLaunch=false, bool quitWithApps=false)
        {
            HideAfterLaunch=hideAfterLaunch;
            QuitWithApps=quitWithApps;
        }

        internal static WindowPreferences Read(string directory)
        {
            string path=Path.Combine(directory,"window-preferences.xml");
            if (!File.Exists(path)) return new WindowPreferences();
            if (new FileInfo(path).Length>4096) throw new InvalidDataException("窗口设置文件过大。");
            var data=XDocument.Load(path).Root;
            if (data==null || data.Name!="windowPreferences") throw new InvalidDataException("无法识别窗口设置。");
            return new WindowPreferences((bool?)data.Attribute("hideAfterLaunch")??false,
                (bool?)data.Attribute("quitWithApps")??false);
        }

        internal void Save(string directory)
        {
            Directory.CreateDirectory(directory);
            var data=new XElement("windowPreferences",new XAttribute("hideAfterLaunch",HideAfterLaunch),
                new XAttribute("quitWithApps",QuitWithApps));
            string path=Path.Combine(directory,"window-preferences.xml");
            string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                data.Save(temp);
                if (File.Exists(path)) File.Replace(temp,path,null);
                else File.Move(temp,path);
            }
            finally { if(File.Exists(temp)) File.Delete(temp); }
        }
    }
}
