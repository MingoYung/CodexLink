using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Controls;
using CodexLink;

internal static partial class DownloadChecks
{
    const string iso="https://releases.ubuntu.com/24.04.5/ubuntu-24.04.5-live-server-amd64.iso";
    const string mirror="https://mirrors.tuna.tsinghua.edu.cn/ubuntu-releases/24.04.5/ubuntu-24.04.5-live-server-amd64.iso";
    static string root;
    static void Check(bool value,string name){if(!value)throw new Exception(name);Console.WriteLine("PASS "+name);}
    static string FilePath(string name){return Path.Combine(root,name);}
    static void Render(DownloadPane pane,string name,int width)
    {
        var content=(FrameworkElement)pane.Window.Content;
        content.InvalidateMeasure();
        content.Measure(new Size(width,Double.PositiveInfinity));content.UpdateLayout();
        content.Measure(new Size(width,Double.PositiveInfinity));
        var size=new Size(width,Math.Ceiling(content.DesiredSize.Height));
        content.Arrange(new Rect(size));content.UpdateLayout();
        var bitmap=new RenderTargetBitmap(width,(int)size.Height,96,96,PixelFormats.Pbgra32);
        bitmap.Render(content);
        var encoder=new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using(var fs=File.Open(FilePath(name+".png"),FileMode.Create))encoder.Save(fs);
    }
    static void Visual()
    {
        var shell=new ShellView();
        var plan=DownloadPlan.FromLink(mirror);
        Check(plan.Origin.AbsoluteUri==iso && plan.Mirror.AbsoluteUri==mirror,"Ubuntu mirror mapped to official source");
        var pane=new DownloadPane(shell.Window,plan);
        Check(pane.Window.Owner==null && pane.Window.ShowInTaskbar && pane.Matches(DownloadPlan.Parse(iso)),"tray-independent window and duplicate key");
        Render(pane,"incoming",538);
        pane.Begin(Path.Combine("Downloads",plan.FileName));
        pane.Meter.Connecting(true);pane.Meter.Report("正在匿名直连公开镜像，完成后核验 SHA-256…");
        pane.Meter.Start(3L*1024*1024*1024);
        pane.Meter.Advance(1200L*1024*1024);pane.Meter.Sample();
        Thread.Sleep(220);pane.Meter.Sample();
        Thread.Sleep(230);pane.Meter.Sample();
        pane.Meter.Advance(1203L*1024*1024);Thread.Sleep(254);pane.Refresh();
        Render(pane,"running",538);Render(pane,"narrow",334);
        Check(pane.Meter.Sample().Rate>0 && pane.Meter.Sample().SecondsLeft>0 && pane.Meter.Sample().Percent==39.1,"rate ETA and progress for >2 GiB");
        Thread.Sleep(240);Check(pane.Meter.Sample().Rate==0,"stall clears speed");
        pane.Meter.Connecting(false);pane.Meter.Report("正在通过专线下载原文件…");pane.Meter.Start(-1);
        pane.Meter.Advance(1024*512);Thread.Sleep(216);pane.Refresh();Render(pane,"unknown",538);
        Check(pane.Meter.Sample().Percent==null && pane.Meter.Sample().Bytes==524288 && pane.Meter.Sample().Rate>0,"unknown length and mirror fallback reset");
        pane.Meter.Verify();pane.Meter.Saving("abcd",true);
        Check(!pane.Meter.Sample().Percent.HasValue,"no completion before publish");
        pane.Meter.Published();pane.Meter.Report("专线下载完成，SHA-256 已核验。");pane.Complete();
        Render(pane,"complete",538);Check(!pane.Matches(plan),"completed pane releases deduplication");
        pane.Window.Close();
        var manual=new DownloadPane(shell.Window,null);
        Render(manual,"manual",538);manual.Input.Text="http://invalid";
        manual.Failed("请输入公开文件的 HTTPS 链接。");
        Render(manual,"error",334);manual.Window.Close();
        foreach(string bad in new[]{"http://example.com/file","https://localhost/test","https://x.local/a","https://127.0.0.1/a",
            "https://name:pw@example.org/test","https://example.com/con.txt"}) {
            try{DownloadPlan.FromLink(bad);throw new Exception("bad URL accepted");}catch(ArgumentException){}
        }
        Check(DownloadPlan.FromLink(iso+"?credential=hidden").Mirror==null && DownloadPlan.FromLink("https://site.example/file").Mirror==null,
            "no unapproved direct path");
        var env=Route.CodexEnvironment(new Uri("http://127.0.0.1:10345"),root);
        Check(env["CODEXLINK_EXE"]==typeof(Route).Assembly.Location,"Harness path injection");
    }
}
