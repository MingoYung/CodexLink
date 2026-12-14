using System;
using System.Drawing;
using System.IO;
using System.Windows.Media.Imaging;

namespace CodexLink
{
    internal sealed partial class Controller
    {
        // The desktop shortcut has a separate icon path so Explorer can refresh it
        // while the original executable is still running. Use the same artwork here.
        static readonly string shortcutIcon=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
            "Project","assets","CodexLink.Wave.ico");
        DateTime iconStamp;
        int iconTicks;

        void RefreshApplicationIcon()
        {
            iconTicks=0;
            try
            {
                var file=new FileInfo(shortcutIcon);
                bool external=file.Exists && file.Length>0 && file.Length<=1024*1024 &&
                    (file.Attributes & FileAttributes.ReparsePoint)==0;
                DateTime stamp=external ? file.LastWriteTimeUtc : DateTime.MinValue;
                if(icon!=null && stamp==iconStamp) return;
                using(var source=external ? File.OpenRead(file.FullName) :
                    typeof(Controller).Assembly.GetManifestResourceStream("CodexLink.ico"))
                {
                    if(source==null) return;
                    var decoder=new IconBitmapDecoder(source,BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnLoad);
                    source.Position=0;
                    // Keep an independent native icon after the source stream closes.
                    Icon next;
                    using(var loaded=new Icon(source,32,32))
                        next=(Icon)Icon.FromHandle(loaded.Handle).Clone();
                    try
                    {
                        view.Window.Icon=decoder.Frames[0];
                        if(tray!=null) tray.Icon=next;
                    }
                    catch {next.Dispose();throw;}
                    var previous=icon;
                    icon=next;
                    iconStamp=stamp;
                    if(previous!=null) previous.Dispose();
                }
            }
            catch(Exception)
            {
                // A partially copied desktop image must not block startup or the next refresh.
            }
            finally
            {
                if(icon==null) icon=Icon.ExtractAssociatedIcon(typeof(Controller).Assembly.Location);
            }
        }
    }
}
