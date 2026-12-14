using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace CodexLink
{
    internal static class BundledLibraries
    {
        public static void Register()
        {
            AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender,ResolveEventArgs args)
            {
                string name=new AssemblyName(args.Name).Name;
                if(name!="YamlDotNet" && name!="Microsoft.Web.WebView2.Core" && name!="Microsoft.Web.WebView2.Wpf") return null;
                using(var input = typeof(BundledLibraries).Assembly.GetManifestResourceStream(name+".dll"))
                {
                    if(input == null) return null;
                    using(var buffer = new MemoryStream())
                    {
                        input.CopyTo(buffer);
                        return Assembly.Load(buffer.ToArray());
                    }
                }
            };
        }

        const string LoaderHash="37996D81F0F3A13E93549F74F722FCE25D70B00E93E4A470C34B75D7231BFD1D";
        static IntPtr webLoader;

        public static void PrepareWebView(string root)
        {
            if(webLoader!=IntPtr.Zero) return;
            string directory=Path.Combine(root,"webview2","1.0.4370.26");
            Directory.CreateDirectory(directory);
            string image=Path.Combine(directory,"WebView2Loader.dll");
            if(!File.Exists(image) || FileDigest(image)!=LoaderHash)
            {
                string temp=image+"."+Guid.NewGuid().ToString("N")+".tmp";
                try
                {
                    using(var resource=typeof(BundledLibraries).Assembly.GetManifestResourceStream("WebView2Loader.dll"))
                    using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)) resource.CopyTo(output);
                    if(FileDigest(temp)!=LoaderHash) throw new InvalidDataException("内置浏览器组件校验失败。");
                    if(File.Exists(image)) File.Replace(temp,image,null); else File.Move(temp,image);
                }
                finally {if(File.Exists(temp)) File.Delete(temp);}
            }
            // Load the checked x64 loader by absolute path, with System32 for its imports.
            webLoader=LoadLibraryEx(image,IntPtr.Zero,0x00000900);
            if(webLoader==IntPtr.Zero) throw new InvalidOperationException("无法加载官网登录组件。");
        }

        static string FileDigest(string path)
        {
            using(var input=File.OpenRead(path))
            using(var sha=SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(input)).Replace("-","");
        }

        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
        static extern IntPtr LoadLibraryEx(string path,IntPtr file,uint flags);
    }
}
