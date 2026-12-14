using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CodexLink
{
    // Import a duplicate of the already bound socket. Keeping it also lets the
    // broker shut down an established TCP connection before withdrawing its filter.
    internal sealed class FoldDeskSignalSocket : IDisposable
    {
        const int SocketLevel=65535;
        sealed class SocketHandle : SafeHandleMinusOneIsInvalid
        {
            public SocketHandle():base(true){}
            protected override bool ReleaseHandle(){return closesocket(handle)==0;}
        }
        [DllImport("ws2_32.dll",ExactSpelling=true)]
        static extern SocketHandle WSASocketW(int family,int type,int protocol,byte[] info,uint group,uint flags);
        [DllImport("ws2_32.dll")] static extern int closesocket(IntPtr handle);
        [DllImport("ws2_32.dll")] static extern int shutdown(SocketHandle handle,int how);
        [DllImport("ws2_32.dll")] static extern int getsockname(SocketHandle handle,[Out]byte[] addr,ref int length);
        [DllImport("ws2_32.dll")] static extern int getpeername(SocketHandle handle,[Out]byte[] addr,ref int length);
        [DllImport("ws2_32.dll")] static extern int getsockopt(SocketHandle handle,int level,int option,out int data,ref int length);
        [DllImport("ws2_32.dll",EntryPoint="getsockopt")] static extern int SocketInfo(SocketHandle handle,int level,int option,[Out]byte[] data,ref int length);
        [DllImport("ws2_32.dll")] static extern int WSAGetLastError();

        readonly SocketHandle handle;
        internal readonly IPAddress Local,Remote;
        internal readonly int Port;
        FoldDeskSignalSocket(SocketHandle handle,IPAddress local,IPAddress remote,int port)
        {this.handle=handle;Local=local;Remote=remote;Port=port;}
        static int Option(SocketHandle handle,int level,int number)
        {
            int data,length=4;
            if(getsockopt(handle,level,number,out data,ref length)!=0 || length!=4)throw new IOException("Invalid socket option");
            return data;
        }
        internal static FoldDeskSignalSocket Import(byte[] info,IPAddress remote,int port,FoldDeskRoute.Adapter adapter)
        {
            if(info==null || info.Length!=628 || port<1024 || port>65535 || !FoldDeskSignalDns.Public(remote))throw new InvalidDataException();
            if(!Socket.OSSupportsIPv4 && !Socket.OSSupportsIPv6)throw new IOException("Winsock unavailable");
            var handle=WSASocketW(-1,-1,-1,info,0,0x81);
            try
            {
                if(handle.IsInvalid || Option(handle,SocketLevel,0x1008)!=(int)SocketType.Stream ||
                    Option(handle,SocketLevel,2)!=0 || Option(handle,SocketLevel,-5)==0)throw new InvalidDataException();
                // Query the imported handle. The client's wire structure is not authoritative.
                var actual=new byte[628];int size=actual.Length;
                if(SocketInfo(handle,SocketLevel,0x2005,actual,ref size)!=0 || size!=actual.Length ||
                    BitConverter.ToInt32(actual,92)!=(int)ProtocolType.Tcp)throw new InvalidDataException();
                byte[] endpoint=new byte[128];int length=endpoint.Length;
                if(getpeername(handle,endpoint,ref length)==0 || WSAGetLastError()!=10057)throw new InvalidDataException();
                length=endpoint.Length;
                if(getsockname(handle,endpoint,ref length)!=0 || length<16)throw new InvalidDataException();
                bool v4=remote.AddressFamily==AddressFamily.InterNetwork;
                if(BitConverter.ToUInt16(endpoint,0)!=(int)remote.AddressFamily || (endpoint[2]<<8|endpoint[3])!=port ||
                    (!v4 && length<28))throw new InvalidDataException();
                int index=Option(handle,v4?0:41,31);
                if(v4)index=IPAddress.NetworkToHostOrder(index);
                if(index!=(int)adapter.Index)throw new InvalidDataException();
                var local=new IPAddress(endpoint.Skip(v4?4:8).Take(v4?4:16).ToArray());
                bool belongs=NetworkInterface.GetAllNetworkInterfaces().Any(n=>{
                    Guid id;return Guid.TryParse(n.Id,out id) && id==adapter.Id && n.OperationalStatus==OperationalStatus.Up &&
                        n.GetIPProperties().UnicastAddresses.Any(u=>u.Address.Equals(local));
                });
                if(!belongs)throw new InvalidDataException();
                return new FoldDeskSignalSocket(handle,local,remote,port);
            }
            catch{handle.Dispose();throw;}
        }
        internal void Disconnect(){if(!handle.IsClosed && !handle.IsInvalid)shutdown(handle,2);}
        public void Dispose(){handle.Dispose();}
    }

    internal sealed partial class TunFence
    {
        static readonly Guid SignalLocalAddress=new Guid("d9ee00de-c1ef-4617-bfe3-ffd8f5a08957");
        static readonly Guid SignalRemoteAddress=new Guid("b235ae9a-1d64-49b8-a44c-5ff3d9095045");
        static Condition SignalAddress(Guid field,IPAddress address,System.Collections.Generic.List<IntPtr> buffers)
        {
            byte[] b=address.GetAddressBytes();
            if(b.Length==4)
            {
                uint number=((uint)b[0]<<24)|((uint)b[1]<<16)|((uint)b[2]<<8)|b[3];
                return Match(field,0,3,new IntPtr((long)number));
            }
            IntPtr data=Alloc(buffers,16);
            Marshal.Copy(b,0,data,16);
            return Match(field,0,11,data);
        }
        internal static TunFence OpenFoldDeskSignal(FoldDeskRoute.Adapter adapter,FoldDeskSignalSocket socket)
        {
            var lease=Engine(true);
            var buffers=new System.Collections.Generic.List<IntPtr>();
            try
            {
                IntPtr app;
                Check(FwpmGetAppIdFromFileName0(FoldDeskRoute.ImagePath,out app));
                try
                {
                    IntPtr luid=Alloc(buffers,8);Marshal.WriteInt64(luid,unchecked((long)adapter.Luid));
                    lease.Transaction(delegate{
                        lease.Rule(socket.Local.AddressFamily==AddressFamily.InterNetwork?V4:V6,0,true,
                            Match(AppId,0,12,app),Match(NextInterface,0,4,luid),Match(Protocol,0,1,new IntPtr(6)),
                            Match(LocalPort,0,2,new IntPtr(socket.Port)),Match(RemotePort,0,2,new IntPtr(443)),
                            SignalAddress(SignalLocalAddress,socket.Local,buffers),SignalAddress(SignalRemoteAddress,socket.Remote,buffers));
                    });
                }
                finally{FwpmFreeMemory0(ref app);}
                return lease;
            }
            catch{lease.Dispose();throw;}
            finally{foreach(var ptr in buffers)Marshal.FreeHGlobal(ptr);}
        }
    }
}
