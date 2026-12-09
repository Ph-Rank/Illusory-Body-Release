// SPDX-License-Identifier: GPL-3.0-only
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace VnUpscaler.WinUI;

public sealed partial class MainWindow
{
    private const string OrderCapability = "IllusoryBody.TheOrder.v2";
    private const string OrderLeasePrefix = "TheOrder.IllusoryBody.v2.";
    private const uint OrderCopyData = 0x004A;
    private const uint OrderProtocol = 0x49424F32; // IBO2
    private bool _handlingOrderLaunch;
    private string? _orderReplyProperty;

    private sealed record OrderLaunchRequest(string Id, nint Caller, uint CallerProcess,
        nint Target, uint GameProcess, long ExpiresAt, uint Effect, uint Display, uint Gpu, uint Rate)
    {
        public nint Lease => GetPropW(Caller, OrderLeasePrefix + Id);
        public bool Valid => ExpiresAt > Environment.TickCount64 && Lease is 1 or 2 &&
            GetWindowThreadProcessId(Caller, out var caller) != 0 && caller == CallerProcess &&
            GetWindowThreadProcessId(Target, out var game) != 0 && game == GameProcess &&
            IsWindowVisible(Target) && !IsIconic(Target);
    }

    internal async void StartTheOrderPlugin()
    {
        AppWindow.IsShownInSwitchers = false;
        _homeActive = false;
        var idleSince = Stopwatch.StartNew();
        var idle = DispatcherQueue.CreateTimer();
        idle.Interval = TimeSpan.FromSeconds(1);
        idle.Tick += (_, _) =>
        {
            if (_handlingOrderLaunch || _working || _runtime.State != "idle") idleSince.Restart();
            else if (idleSince.Elapsed >= TimeSpan.FromSeconds(12)) { idle.Stop(); ExitFromTray(); }
        };
        Closed += (_, _) => idle.Stop();
        idle.Start();
        await ConnectAsync();
        if (!_closed) _statusTimer.Start();
    }

    private nint ReceiveOrderLaunch(nuint sender, nint detail)
    {
        if (!App.TheOrderPlugin || _closed || _handlingOrderLaunch || sender == 0 || detail == 0) return 0;
        var copy = Marshal.PtrToStructure<OrderCopy>(detail);
        if (copy.Kind != OrderProtocol || copy.Bytes is < 24 or > 320 || copy.Bytes % 2 != 0 || copy.Data == 0) return 0;
        var parts = Marshal.PtrToStringUni(copy.Data, copy.Bytes / 2)?.Split(' ');
        if (parts is not { Length: 9 } || !Guid.TryParseExact(parts[0], "N", out var id) ||
            !uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var caller) || caller == 0 ||
            !uint.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var game) || game == 0 || game == caller ||
            !nuint.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var target) || target == 0 ||
            !long.TryParse(parts[4], NumberStyles.None, CultureInfo.InvariantCulture, out var expires) ||
            expires <= Environment.TickCount64 || expires - Environment.TickCount64 > 60_000 ||
            !uint.TryParse(parts[5], NumberStyles.None, CultureInfo.InvariantCulture, out var effect) || effect > 3 ||
            !uint.TryParse(parts[6], NumberStyles.None, CultureInfo.InvariantCulture, out var display) || display > 1 ||
            !uint.TryParse(parts[7], NumberStyles.None, CultureInfo.InvariantCulture, out var gpu) || gpu > 2 ||
            !uint.TryParse(parts[8], NumberStyles.None, CultureInfo.InvariantCulture, out var rate) || rate is not (0 or 30 or 60 or 120))
            return 0;

        var request = new OrderLaunchRequest(id.ToString("N"), (nint)sender, caller, (nint)target, game, expires, effect, display, gpu, rate);
        if (request.Lease != 1 || !request.Valid) return 0;
        var reply = $"{OrderCapability}.{request.Id}";
        if (reply == _orderReplyProperty) return 0;
        if (_orderReplyProperty is { } old) RemovePropW(_hwnd, old);
        if (!SetPropW(_hwnd, reply, 1)) return 0;
        _orderReplyProperty = reply;
        _handlingOrderLaunch = true;
        if (DispatcherQueue.TryEnqueue(async () => await HandleOrderLaunchAsync(request, reply))) return 1;
        _handlingOrderLaunch = false;
        RemovePropW(_hwnd, reply);
        return 0;
    }

    private async Task HandleOrderLaunchAsync(OrderLaunchRequest request, string reply)
    {
        int outcome = 6;
        HostSession? launchedHost = null;
        try
        {
            var ready = Stopwatch.StartNew();
            while (!_closed && request.Valid && (!_ready || _working) && ready.Elapsed < TimeSpan.FromSeconds(5))
                await Task.Delay(125);
            var host = _host;
            if (_closed || !request.Valid) { outcome = 4; return; }
            if (host is null || !_ready) return;
            if (_runtime.State != "idle" || _working || _requestingCapture) { outcome = 7; return; }

            // Its own package identity gives the plugin a separate Windows capture decision.
            // The checked Launch button authorizes only the foreground game validated by The Order.
            if (GetForegroundWindow() != request.Target) { outcome = 4; return; }
            using var permissionLifetime = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var permissionTimer = DispatcherQueue.CreateTimer();
            permissionTimer.Interval = TimeSpan.FromMilliseconds(250);
            permissionTimer.Tick += (_, _) => { if (_closed || !request.Valid) permissionLifetime.Cancel(); };
            permissionTimer.Start();
            try
            {
                if (!await RequestCaptureAsync(cancellation: permissionLifetime.Token, requestBorderless: false)
                    .WaitAsync(permissionLifetime.Token))
                { outcome = request.Valid ? 5 : 4; return; }
            }
            catch (OperationCanceledException) when (permissionLifetime.IsCancellationRequested)
            { outcome = !_closed && request.Valid ? 5 : 4; return; }
            finally { permissionTimer.Stop(); }
            if (!request.Valid || _closed || _host != host) { outcome = 4; return; }

            // The confirmation authorizes this exact target. Windows can decline foreground transfer.
            if (GetForegroundWindow() != request.Target) SetForegroundWindow(request.Target);
            var focus = Stopwatch.StartNew();
            while (request.Valid && GetForegroundWindow() != request.Target && focus.Elapsed < TimeSpan.FromSeconds(4))
                await Task.Delay(100);
            if (!request.Valid || GetForegroundWindow() != request.Target) { outcome = 4; return; }
            if (_runtime.State != "idle" || _working || _host != host) { outcome = 7; return; }

            // The manager alone retains and verifies the process handle. Ask it to recheck
            // the exact generation after consent, before sending anything to the renderer.
            if (!SetPropW(_hwnd, reply, 8)) return;
            var revalidation = Stopwatch.StartNew();
            while (!_closed && request.Valid && request.Lease != 2 && revalidation.Elapsed < TimeSpan.FromSeconds(3))
                await Task.Delay(80);
            if (_closed || !request.Valid || request.Lease != 2 || GetForegroundWindow() != request.Target)
            { outcome = 4; return; }

            launchedHost = host;
            var result = await host.RequestAsync(new
            {
                op = "startForTheOrder", request = request.Id, window = (ulong)(nuint)request.Target,
                process = request.GameProcess, owner = (ulong)(nuint)request.Caller, ownerProcess = request.CallerProcess,
                effect = request.Effect, display = request.Display, gpu = request.Gpu, rate = request.Rate
            }, TimeSpan.FromSeconds(4));
            if (_closed || _host != host || !result.Ok) return;
            ApplySnapshot(result);
            RefreshView();

            var picture = Stopwatch.StartNew();
            while (!_closed && _host == host && request.Valid && picture.Elapsed < TimeSpan.FromSeconds(15))
            {
                if (result.Runtime.OrderLaunch != request.Id) return;
                if (result.Runtime.OrderFramePresented) { outcome = 2; return; }
                if (result.Runtime.State == "idle") return;
                await Task.Delay(220);
                if (!request.Valid) break;
                result = await host.RequestAsync(new { op = "status" }, TimeSpan.FromSeconds(3));
            }
            if (!request.Valid) outcome = 4;
        }
        catch (Exception error) when (IsSessionError(error) || error is COMException)
        { Debug.WriteLine(error); }
        finally
        {
            if (outcome != 2 && launchedHost is { } host && !_closed && _host == host)
            {
                try { await host.RequestAsync(new { op = "cancelForTheOrder", request = request.Id }, TimeSpan.FromSeconds(2)); }
                catch (Exception error) when (IsSessionError(error)) { Debug.WriteLine(error); }
            }
            if (!_closed) SetPropW(_hwnd, reply, outcome);
            _handlingOrderLaunch = false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OrderCopy { public nuint Kind; public int Bytes; public nint Data; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetPropW(nint window, string key, nint value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint GetPropW(nint window, string key);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint RemovePropW(nint window, string key);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
}
