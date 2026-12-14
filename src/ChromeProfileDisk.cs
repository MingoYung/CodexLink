using System;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CodexLink
{
    // The disk is attached only while this handle is alive. Windows reclaims it
    // on process exit as well as on a normal release.
    internal sealed class ChromeProfileDisk : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        struct StorageType
        {
            internal uint Device;
            internal Guid Vendor;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct Parameters
        {
            internal uint Version, Value;
        }
        [DllImport("virtdisk.dll",CharSet=CharSet.Unicode)]
        static extern int OpenVirtualDisk(ref StorageType type,string path,uint access,uint flags,ref Parameters options,out SafeFileHandle disk);
        [DllImport("virtdisk.dll")]
        static extern int AttachVirtualDisk(SafeFileHandle disk,IntPtr security,uint flags,uint providerFlags,ref Parameters options,IntPtr overlapped);
        [DllImport("virtdisk.dll",CharSet=CharSet.Unicode)]
        static extern int GetVirtualDiskPhysicalPath(SafeFileHandle disk,ref uint bytes,StringBuilder path);
        [StructLayout(LayoutKind.Explicit,Size=32)]
        struct LoadedInfo
        {
            [FieldOffset(0)] internal uint Version;
            [FieldOffset(8)] internal int IsLoaded;
        }
        [DllImport("virtdisk.dll")]
        static extern int GetVirtualDiskInformation(SafeFileHandle disk,ref uint bytes,ref LoadedInfo info,IntPtr used);
        readonly SafeFileHandle disk;
        public readonly int DiskNumber;

        ChromeProfileDisk(SafeFileHandle disk,int diskNumber)
        {
            this.disk = disk;
            DiskNumber = diskNumber;
        }

        static SafeFileHandle Open(string image,uint access)
        {
            var type = new StorageType { Device=3, Vendor=new Guid("EC984AEC-A0F9-47E9-901F-71415A66345B") };
            var parameters = new Parameters { Version=1, Value=1 };
            SafeFileHandle handle;
            int result = OpenVirtualDisk(ref type,image,access,0,ref parameters,out handle);
            if (result != 0) throw new Win32Exception(result,"无法打开 Chrome 账号卷（" + result + "）。");
            return handle;
        }

        internal static bool IsAttached(string image)
        {
            using(var handle=Open(image,0x00080000)) // GET_INFO alone does not mount the disk.
            {
                var info=new LoadedInfo { Version=13 }; // GET_VIRTUAL_DISK_INFO_IS_LOADED
                uint bytes=(uint)Marshal.SizeOf(info);
                int result=GetVirtualDiskInformation(handle,ref bytes,ref info,IntPtr.Zero);
                if (result!=0) throw new Win32Exception(result,"无法核对 Chrome 账号卷的挂载状态（"+result+"）。");
                return info.IsLoaded!=0;
            }
        }

        public static ChromeProfileDisk Attach(string image)
        {
            var handle=Open(image,0x00020000 | 0x00080000); // ATTACH_RW, GET_INFO
            try
            {
                var parameters=new Parameters { Version=1 };
                const uint noDriveLetter = 2; // Deliberately omit PERMANENT_LIFETIME.
                int result = AttachVirtualDisk(handle,IntPtr.Zero,noDriveLetter,0,ref parameters,IntPtr.Zero);
                if (result != 0) throw new Win32Exception(result,"无法挂载 Chrome 账号卷（" + result + "）。");
                var path = new StringBuilder(260);
                uint size = (uint)path.Capacity * 2;
                result = GetVirtualDiskPhysicalPath(handle,ref size,path);
                if (result != 0) throw new Win32Exception(result,"无法确定 Chrome 账号卷的磁盘身份（" + result + "）。");
                string device = path.ToString();
                const string prefix = @"\\.\PhysicalDrive";
                int number;
                if (!device.StartsWith(prefix,StringComparison.OrdinalIgnoreCase) ||
                    !Int32.TryParse(device.Substring(prefix.Length),NumberStyles.None,CultureInfo.InvariantCulture,out number))
                    throw new InvalidOperationException("Windows 返回了不可识别的 Chrome 账号卷设备名。");
                return new ChromeProfileDisk(handle,number);
            }
            catch { handle.Dispose(); throw; }
        }

        public void Dispose() { disk.Dispose(); }
    }
}
