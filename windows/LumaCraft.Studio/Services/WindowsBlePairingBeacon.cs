using System.Net;
using System.Net.Sockets;
using System.Text;
using LumaCraft.Core.PhoneSync;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Storage.Streams;

namespace LumaCraft.Studio.Services;

/// <summary>
/// Windows BLE 配对广播（docs/p2p-v2.md 2.2）：
/// Manufacturer Data = "L2B1" + IPv4 四段 + 端口 uint16 BE + 8 字节票据。
/// 蓝牙关闭、无适配器或 WinRT API 不可用时返回 false 并给出诊断，
/// 不会影响 HTTP / UDP / P2P 等其他路径。
/// </summary>
public sealed class WindowsBlePairingBeacon : IPairingBeacon
{
    private readonly object _sync = new();
    private BluetoothLEAdvertisementPublisher? _publisher;
    private string _signature = string.Empty;

    public bool Update(string ticketHex, string ipv4, int port, out string? error)
    {
        error = null;

        if (!P2PKeyDerivation.IsHex(ticketHex, P2PProtocol.TicketHexLength))
        {
            error = "BLE 票据格式无效。";
            return false;
        }

        if (!IPAddress.TryParse(ipv4, out IPAddress? address) ||
            address.AddressFamily != AddressFamily.InterNetwork)
        {
            error = "BLE 广播需要有效的 IPv4 地址。";
            return false;
        }

        if (port is < 1 or > 65535)
        {
            error = "BLE 广播端口无效。";
            return false;
        }

        string signature = $"{ticketHex}|{ipv4}|{port}";
        lock (_sync)
        {
            if (_publisher is not null &&
                string.Equals(_signature, signature, StringComparison.Ordinal))
            {
                return true;
            }

            StopLocked();
        }

        try
        {
            byte[] ticket = P2PKeyDerivation.HexToBytes(ticketHex);
            var writer = new DataWriter();
            try
            {
                writer.WriteBytes(Encoding.ASCII.GetBytes(P2PProtocol.BleMagic));
                writer.WriteBytes(address.GetAddressBytes());
                writer.WriteByte((byte)(port >> 8));
                writer.WriteByte((byte)(port & 0xFF));
                writer.WriteBytes(ticket);

                var advertisement = new BluetoothLEAdvertisement();
                advertisement.ManufacturerData.Add(new BluetoothLEManufacturerData(
                    P2PProtocol.BleCompanyId, writer.DetachBuffer()));

                var publisher = new BluetoothLEAdvertisementPublisher(advertisement);
                publisher.Start();

                lock (_sync)
                {
                    _publisher = publisher;
                    _signature = signature;
                }

                return true;
            }
            finally
            {
                writer.Dispose();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            Stop();
            error = $"蓝牙广播不可用：{ex.Message}";
            return false;
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            StopLocked();
        }
    }

    private void StopLocked()
    {
        BluetoothLEAdvertisementPublisher? publisher = _publisher;
        _publisher = null;
        _signature = string.Empty;
        try
        {
            publisher?.Stop();
        }
        catch (Exception)
        {
            // 蓝牙已关闭 / 广播已停止
        }
    }
}
