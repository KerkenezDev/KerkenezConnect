using System;
using System.Collections;
using System.Runtime.InteropServices;

namespace KerkenezConnect.Services.Rclone
{
    public enum WindowsNetworkCategory
    {
        Unknown = -1,
        Public = 0,
        Private = 1,
        Domain = 2
    }

    /// <summary>
    /// Zero-NuGet Windows Network Profile detector via INetworkListManager COM interop.
    /// Used to warn before (or block/auto-stop) Open LAN Web Serve on Public Wi-Fi networks.
    /// </summary>
    public static class WindowsNetworkProfileGuard
    {
        private const int NLM_ENUM_NETWORK_CONNECTED = 1;

        [ComImport]
        [Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B")]
        private class NetworkListManagerClass
        {
        }

        [ComImport]
        [Guid("DCB00000-570F-4A9B-8D69-199FDBA5723B")]
        [InterfaceType(ComInterfaceType.InterfaceIsDual)]
        private interface INetworkListManager
        {
            [DispId(1)]
            IEnumerable GetNetworks(int Flags);
        }

        [ComImport]
        [Guid("DCB00002-570F-4A9B-8D69-199FDBA5723B")]
        [InterfaceType(ComInterfaceType.InterfaceIsDual)]
        private interface INetwork
        {
            [DispId(1)] string GetName();
            [DispId(2)] void SetName([MarshalAs(UnmanagedType.BStr)] string szNameNew);
            [DispId(3)] string GetDescription();
            [DispId(4)] void SetDescription([MarshalAs(UnmanagedType.BStr)] string szDescription);
            [DispId(5)] Guid GetNetworkId();
            [DispId(6)] int GetDomainType();
            [DispId(7)] IEnumerable GetNetworkConnections();
            [DispId(8)] bool IsConnectedToInternet { get; }
            [DispId(9)] bool IsConnected { get; }
            [DispId(10)] int GetCategory();
        }

        public static WindowsNetworkCategory GetActiveNetworkCategory()
        {
            object? managerObj = null;
            IEnumerable? networks = null;
            try
            {
                managerObj = new NetworkListManagerClass();
                var manager = (INetworkListManager)managerObj;
                networks = manager.GetNetworks(NLM_ENUM_NETWORK_CONNECTED);

                bool sawPrivate = false;
                bool sawDomain = false;

                foreach (object? item in networks)
                {
                    if (item == null) continue;
                    try
                    {
                        var network = (INetwork)item;
                        int category = network.GetCategory();
                        if (category == (int)WindowsNetworkCategory.Public)
                        {
                            return WindowsNetworkCategory.Public;
                        }
                        if (category == (int)WindowsNetworkCategory.Domain) sawDomain = true;
                        else if (category == (int)WindowsNetworkCategory.Private) sawPrivate = true;
                    }
                    finally
                    {
                        if (Marshal.IsComObject(item))
                        {
                            try { Marshal.FinalReleaseComObject(item); } catch { }
                        }
                    }
                }

                if (sawDomain) return WindowsNetworkCategory.Domain;
                if (sawPrivate) return WindowsNetworkCategory.Private;
                return WindowsNetworkCategory.Unknown;
            }
            catch
            {
                return WindowsNetworkCategory.Unknown;
            }
            finally
            {
                if (networks != null && Marshal.IsComObject(networks))
                {
                    try { Marshal.FinalReleaseComObject(networks); } catch { }
                }
                if (managerObj != null && Marshal.IsComObject(managerObj))
                {
                    try { Marshal.FinalReleaseComObject(managerObj); } catch { }
                }
            }
        }
    }
}
