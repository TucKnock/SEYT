using System;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace ELD.LcdYouTube
{
    internal static class LcdPublicMediaHost
    {
        public static string DirectHost(string address)
        {
            if (LcdSharedMediaSource.TryParse(address, out var direct, out var youtubeId) && youtubeId == null)
                return new Uri(direct).IdnHost;
            return null;
        }

        public static async Task<bool> IsPublicAsync(string host)
        {
            Task<bool> result = ResolveAsync(host);
            return await Task.WhenAny(result, Task.Delay(1500)).ConfigureAwait(false) == result &&
                await result.ConfigureAwait(false);
        }

        static async Task<bool> ResolveAsync(string host)
        {
            try
            {
                IPAddress[] addresses = await Dns.GetHostAddressesAsync(host + ".").ConfigureAwait(false);
                if (addresses.Length == 0) return false;
                foreach (var address in addresses)
                    if (!IsPublic(address)) return false;
                return true;
            }
            catch (SocketException) { return false; }
            catch (ArgumentException) { return false; }
        }

        internal static bool IsPublic(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            byte[] ip = address.GetAddressBytes();
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                // Accept global unicast, excluding special-purpose, documentation and transition space.
                return (ip[0] & 0xe0) == 0x20 && !(ip[0] == 0x20 && ip[1] == 0x02) &&
                    !(ip[0] == 0x20 && ip[1] == 0x01 && (ip[2] <= 1 || ip[2] == 0x0d && ip[3] == 0xb8)) &&
                    !(ip[0] == 0x3f && ip[1] == 0xff && (ip[2] & 0xf0) == 0);
            }
            if (address.AddressFamily != AddressFamily.InterNetwork) return false;
            return ip[0] != 0 && ip[0] != 10 && ip[0] != 127 && ip[0] < 224 &&
                !(ip[0] == 100 && (ip[1] & 0xc0) == 0x40) &&
                !(ip[0] == 169 && ip[1] == 254) && !(ip[0] == 172 && (ip[1] & 0xf0) == 16) &&
                !(ip[0] == 192 && (ip[1] == 168 || ip[1] == 0 && (ip[2] == 0 || ip[2] == 2) || ip[1] == 88 && ip[2] == 99)) &&
                !(ip[0] == 198 && (ip[1] == 18 || ip[1] == 19 || ip[1] == 51 && ip[2] == 100)) &&
                !(ip[0] == 203 && ip[1] == 0 && ip[2] == 113);
        }
    }
}
