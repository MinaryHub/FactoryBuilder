using System.Net;
using System.Net.Sockets;

/// <summary>테스트용 최소 Modbus TCP 서버 (FC01·FC02·FC0F). 실제 PLC 대신 실장비 입출력 경로를 검증한다.</summary>
public sealed class FakeModbusServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<TcpClient> _clients = [];
    public bool[] DiscreteInputs { get; } = new bool[256];
    public bool[] Coils { get; } = new bool[256];
    public ushort[] HoldingRegisters { get; } = new ushort[256];
    public ushort[] InputRegisters { get; } = new ushort[256];
    private readonly List<AxisEmu> _axes = [];

    /// <summary>PLC 위치결정 축 흉내: 원점 시작 코일 → (지연) 원점 완료, 이동 시작 코일 ↑ → 이동 중 → (지연) 현재 위치 = 목표.</summary>
    public sealed class AxisEmu
    {
        public int HomeStartCoil, HomeDoneDi, MoveStartCoil, BusyDi, TargetHr, ActualIr;
        public int? StopCoil;
        public int DelayMs = 80;
        public bool HomingWorks = true;
        public bool StopSeen;
        internal bool LastMove;
        internal DateTime? HomeAt, MoveAt;
    }

    public void EmulateAxis(AxisEmu axis)
    {
        lock (_axes) _axes.Add(axis);
        if (_axes.Count == 1) _ = Task.Run(AxisLoop);
    }

    private async Task AxisLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            lock (_axes)
            {
                foreach (var a in _axes)
                {
                    var now = DateTime.UtcNow;
                    if (a.StopCoil is { } sc && Coils[sc])
                    {
                        a.StopSeen = true;
                        a.MoveAt = null;
                        DiscreteInputs[a.BusyDi] = false;
                    }
                    if (Coils[a.HomeStartCoil] && !DiscreteInputs[a.HomeDoneDi] && a.HomingWorks)
                    {
                        a.HomeAt ??= now.AddMilliseconds(a.DelayMs);
                        if (now >= a.HomeAt) { DiscreteInputs[a.HomeDoneDi] = true; InputRegisters[a.ActualIr] = 0; InputRegisters[a.ActualIr + 1] = 0; a.HomeAt = null; }
                    }
                    var move = Coils[a.MoveStartCoil];
                    if (move && !a.LastMove) { DiscreteInputs[a.BusyDi] = true; a.MoveAt = now.AddMilliseconds(a.DelayMs); }
                    a.LastMove = move;
                    if (a.MoveAt is { } t && now >= t)
                    {
                        InputRegisters[a.ActualIr] = HoldingRegisters[a.TargetHr];
                        InputRegisters[a.ActualIr + 1] = HoldingRegisters[a.TargetHr + 1];
                        DiscreteInputs[a.BusyDi] = false;
                        a.MoveAt = null;
                    }
                }
            }
            try { await Task.Delay(5, _cts.Token); } catch { return; }
        }
    }
    public int Port { get; }

    public FakeModbusServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoop);
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }
            lock (_clients) _clients.Add(client);
            _ = Task.Run(() => Serve(client));
        }
    }

    private void Serve(TcpClient client)
    {
        try
        {
            var s = client.GetStream();
            while (!_cts.IsCancellationRequested)
            {
                var h = Read(s, 7);
                var len = (h[4] << 8) | h[5];
                var pdu = Read(s, len - 1);
                var fc = pdu[0];
                var start = (pdu[1] << 8) | pdu[2];
                var qty = (pdu[3] << 8) | pdu[4];
                byte[] resp;
                if (fc is 0x01 or 0x02)
                {
                    var src = fc == 0x01 ? Coils : DiscreteInputs;
                    var bc = (qty + 7) / 8;
                    resp = new byte[2 + bc];
                    resp[0] = fc; resp[1] = (byte)bc;
                    for (var i = 0; i < qty; i++) if (src[start + i]) resp[2 + i / 8] |= (byte)(1 << (i % 8));
                }
                else if (fc is 0x03 or 0x04)
                {
                    var src = fc == 0x03 ? HoldingRegisters : InputRegisters;
                    resp = new byte[2 + qty * 2];
                    resp[0] = fc; resp[1] = (byte)(qty * 2);
                    for (var i = 0; i < qty; i++) { resp[2 + i * 2] = (byte)(src[start + i] >> 8); resp[3 + i * 2] = (byte)src[start + i]; }
                }
                else if (fc == 0x10)
                {
                    for (var i = 0; i < qty; i++) HoldingRegisters[start + i] = (ushort)((pdu[6 + i * 2] << 8) | pdu[7 + i * 2]);
                    resp = new byte[] { fc, pdu[1], pdu[2], pdu[3], pdu[4] };
                }
                else if (fc == 0x0F)
                {
                    for (var i = 0; i < qty; i++) Coils[start + i] = (pdu[6 + i / 8] & (1 << (i % 8))) != 0;
                    resp = new byte[] { fc, pdu[1], pdu[2], pdu[3], pdu[4] };
                }
                else
                {
                    resp = new byte[] { (byte)(fc | 0x80), 0x01 };
                }
                var frame = new byte[7 + resp.Length];
                frame[0] = h[0]; frame[1] = h[1];
                frame[4] = (byte)((resp.Length + 1) >> 8); frame[5] = (byte)(resp.Length + 1);
                frame[6] = h[6];
                resp.CopyTo(frame, 7);
                s.Write(frame);
            }
        }
        catch { /* 연결 종료 */ }
        finally { client.Dispose(); }
    }

    private static byte[] Read(NetworkStream s, int n)
    {
        var b = new byte[n];
        var r = 0;
        while (r < n)
        {
            var k = s.Read(b, r, n - r);
            if (k <= 0) throw new IOException("closed");
            r += k;
        }
        return b;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        lock (_clients) foreach (var c in _clients) c.Dispose();
    }
}
