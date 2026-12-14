using System.Net;

namespace CodexLink
{
    internal static class DownloadRouting
    {
        internal static bool Public(IPAddress ip)
        {
            if(ip.IsIPv4MappedToIPv6) ip=ip.MapToIPv4();
            var b=ip.GetAddressBytes();
            if(b.Length==16) return (b[0]&0xe0)==0x20 && !(b[0]==0x20 && b[1]==1 && b[2]==0x0d && b[3]==0xb8);
            return b[0]>0 && b[0]<224 && b[0]!=10 && b[0]!=127 &&
                !(b[0]==169 && b[1]==254) && !(b[0]==172 && b[1]>=16 && b[1]<=31) &&
                !(b[0]==192 && (b[1]==168 || (b[1]==0 && (b[2]==0 || b[2]==2)))) &&
                !(b[0]==100 && b[1]>=64 && b[1]<128) &&
                !(b[0]==198 && (b[1]==18 || b[1]==19 || (b[1]==51 && b[2]==100))) &&
                !(b[0]==203 && b[1]==0 && b[2]==113);
        }
    }
}
