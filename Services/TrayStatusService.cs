using System.Net.NetworkInformation;
using System.Net.Sockets;
using Dock2.Interop;

namespace Dock2.Services;

public enum NetworkKind
{
    None,
    Wlan,
    Ethernet,
}

/// <summary>托盘状态探测：电池是否存在、当前上网方式是 WLAN / 以太网 / 无网络。</summary>
public static class TrayStatusService
{
    /// <summary>设备是否有电池（台式机无电池返回 false）。</summary>
    public static bool HasBattery()
    {
        if (!NativeMethods.GetSystemPowerStatus(out NativeMethods.SYSTEM_POWER_STATUS status)) return false;
        if (status.BatteryFlag == 255) return false;          // 未知
        return (status.BatteryFlag & 128) == 0;               // 128 = 无系统电池
    }

    /// <summary>电池电量百分比；未知返回 -1。</summary>
    public static int BatteryPercent()
    {
        if (!NativeMethods.GetSystemPowerStatus(out NativeMethods.SYSTEM_POWER_STATUS status)) return -1;
        return status.BatteryLifePercent <= 100 ? status.BatteryLifePercent : -1;
    }

    /// <summary>是否正在充电。</summary>
    public static bool IsCharging()
    {
        if (!NativeMethods.GetSystemPowerStatus(out NativeMethods.SYSTEM_POWER_STATUS status)) return false;
        return status.ACLineStatus == 1 && (status.BatteryFlag & 8) != 0;
    }

    /// <summary>当前上网方式：优先以太网，其次 WLAN，否则无网络。</summary>
    public static NetworkKind GetNetworkKind()
    {
        bool wlan = false;
        bool ethernet = false;

        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                if (!HasUsableAddress(ni)) continue;

                switch (ni.NetworkInterfaceType)
                {
                    case NetworkInterfaceType.Wireless80211:
                        wlan = true;
                        break;
                    case NetworkInterfaceType.Ethernet:
                    case NetworkInterfaceType.GigabitEthernet:
                    case NetworkInterfaceType.FastEthernetT:
                    case NetworkInterfaceType.FastEthernetFx:
                    case NetworkInterfaceType.Ethernet3Megabit:
                        ethernet = true;
                        break;
                }
            }
        }
        catch
        {
            // 枚举网卡失败时按无网络处理
        }

        if (ethernet) return NetworkKind.Ethernet;
        if (wlan) return NetworkKind.Wlan;
        return NetworkKind.None;
    }

    private static bool HasUsableAddress(NetworkInterface ni)
    {
        try
        {
            IPInterfaceProperties props = ni.GetIPProperties();
            foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                string ip = ua.Address.ToString();
                if (!ip.StartsWith("169.254.", StringComparison.Ordinal)) return true; // 排除 APIPA
            }

            return props.GatewayAddresses.Count > 0;
        }
        catch
        {
            return false;
        }
    }
}
