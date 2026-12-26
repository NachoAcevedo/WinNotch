using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace PersonalCards;

/// <summary>
/// Abre Outlook clásico sin ventana (solo el ícono en la bandeja), con el perfil y la sesión de
/// siempre, y lo mantiene vivo mientras WinNotch esté abierto: arrancado por automatización,
/// Outlook se cierra solo cuando nadie lo usa. Si después se abre la ventana de Outlook, usa
/// este mismo proceso.
/// </summary>
internal static class OutlookKeeper
{
    private static readonly object Gate = new();
    private static Thread? _thread;
    private static CancellationTokenSource? _stop;

    public static void Start(Action<string> log)
    {
        lock (Gate)
        {
            if (_thread is { IsAlive: true } && _stop?.IsCancellationRequested == false) return;
            var stop = new CancellationTokenSource();
            _stop = stop;
            _thread = new Thread(() =>
            {
                object? app = null;
                try
                {
                    stop.Token.ThrowIfCancellationRequested();
                    var type = Type.GetTypeFromProgID("Outlook.Application");
                    if (type == null) { log("Outlook clásico no está instalado"); return; }
                    app = Activator.CreateInstance(type);
                    stop.Token.ThrowIfCancellationRequested();
                    object profile = DefaultProfile() ?? Type.Missing;
                    LogonWithRetry(app!, profile, log, stop.Token);
                    stop.Token.ThrowIfCancellationRequested();
                    log("Outlook abierto en la bandeja");
                    var dispatcher = Dispatcher.CurrentDispatcher;
                    using var cancellation = stop.Token.Register(() => dispatcher.BeginInvokeShutdown(DispatcherPriority.Send));
                    if (!stop.IsCancellationRequested) Dispatcher.Run();
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { log("no se pudo abrir Outlook en la bandeja: " + ex.Message); }
                finally
                {
                    if (app != null && Marshal.IsComObject(app)) Marshal.ReleaseComObject(app);
                    lock (Gate)
                    {
                        if (ReferenceEquals(_stop, stop)) { _stop = null; _thread = null; }
                    }
                    stop.Dispose();
                }
            }) { IsBackground = true, Name = "WinNotch.OutlookKeeper" };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }
    }

    private const int RpcECallRejected = unchecked((int)0x80010001);
    private const int RpcEServerCallRetryLater = unchecked((int)0x8001010A);

    /// <summary>
    /// Mientras Outlook arranca rechaza las llamadas (RPC_E_CALL_REJECTED). Se reintenta hasta
    /// ~90 s; si no responde, igual se conserva la referencia para que no se cierre solo.
    /// </summary>
    private static void LogonWithRetry(object app, object profile, Action<string> log, CancellationToken token)
    {
        for (int attempt = 1; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                ((dynamic)app).GetNamespace("MAPI").Logon(profile, Type.Missing, false, false);
                return;
            }
            catch (COMException ex) when ((ex.HResult == RpcECallRejected || ex.HResult == RpcEServerCallRetryLater) && attempt < 45)
            {
                if (token.WaitHandle.WaitOne(2000)) token.ThrowIfCancellationRequested();
            }
            catch (Exception ex)
            {
                log("Logon en Outlook falló (se mantiene abierto): " + ex.Message);
                return;
            }
        }
    }

    /// <summary>Perfil predeterminado de Outlook (el que usa al abrirse normalmente).</summary>
    private static string? DefaultProfile()
    {
        foreach (var version in new[] { "16.0", "15.0" })
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"Software\Microsoft\Office\{version}\Outlook");
            if (key?.GetValue("DefaultProfile") is string name && name.Length > 0) return name;
        }
        return null;
    }

    /// <summary>Suelta la referencia: si Outlook no tiene ventana abierta, se cierra solo.</summary>
    public static void Stop()
    {
        lock (Gate) _stop?.Cancel();
    }
}
