using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace GatewayApi.Controllers;

[ApiController]
[Route("api/[controller]")]
public class GatewayController : ControllerBase
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<GatewayController> _logger;

    public GatewayController(IHttpClientFactory httpClientFactory, ILogger<GatewayController> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    // Invocar desde Postman: GET /api/gateway/call-backend
    [HttpGet("call-backend")]
    public Task<IActionResult> CallBackend() =>
        InvocarBackendConTimeoutAsync("api/process/long-task", TimeSpan.FromSeconds(15));

    // Escenario 1: transacción completa. Timeout generoso (30s) porque el BackendApi debe
    // responder rápido (INSERT + COMMIT sin demoras artificiales).
    [HttpGet("call-backend-transaccion-exitosa")]
    public Task<IActionResult> CallBackendTransaccionExitosa() =>
        InvocarBackendConTimeoutAsync("api/process/transaccion?escenario=exitosa", TimeSpan.FromSeconds(30));

    // Escenario 2: falla real en SQL Server (RAISERROR) -> ROLLBACK nativo en BackendApi.
    // Timeout generoso también, ya que el error se dispara casi de inmediato tras insertar.
    [HttpGet("call-backend-transaccion-error")]
    public Task<IActionResult> CallBackendTransaccionError() =>
        InvocarBackendConTimeoutAsync("api/process/transaccion?escenario=error", TimeSpan.FromSeconds(30));

    // Escenario 3: el cliente se cansa de esperar. El BackendApi retrasa el COMMIT 20s, pero acá
    // solo esperamos 15s antes de abortar la conexión (igual que call-backend-transaccion).
    [HttpGet("call-backend-transaccion-timeout")]
    public Task<IActionResult> CallBackendTransaccionTimeout() =>
        InvocarBackendConTimeoutAsync("api/process/transaccion?escenario=timeout", TimeSpan.FromSeconds(15));

    // Se mantiene por compatibilidad con pruebas anteriores: es un alias del escenario de timeout.
    [HttpGet("call-backend-transaccion")]
    public Task<IActionResult> CallBackendTransaccion() => CallBackendTransaccionTimeout();

    private async Task<IActionResult> InvocarBackendConTimeoutAsync(string ruta, TimeSpan timeout)
    {
        var httpClient = _httpClientFactory.CreateClient("BackendApi");

        // Al vencer este timeout se cancela el CancellationToken y HttpClient aborta la conexión
        // con el BackendApi de forma abrupta (independientemente de lo que pase del lado del servidor).
        using var timeoutCts = new CancellationTokenSource(timeout);

        _logger.LogInformation(
            "Invocando a BackendApi ({Ruta}). Timeout configurado en {Timeout:0}s.", ruta, timeout.TotalSeconds);

        var stopwatch = Stopwatch.StartNew();
        try
        {
            var response = await httpClient.GetAsync(ruta, timeoutCts.Token);
            stopwatch.Stop();

            var body = await response.Content.ReadAsStringAsync();
            _logger.LogInformation(
                "BackendApi respondió en {Elapsed:0.0}s con status {Status}.",
                stopwatch.Elapsed.TotalSeconds, response.StatusCode);

            return Ok(new
            {
                message = "Respuesta recibida antes del timeout",
                elapsedSeconds = stopwatch.Elapsed.TotalSeconds,
                backendStatus = (int)response.StatusCode,
                backendBody = body
            });
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            stopwatch.Stop();
            _logger.LogWarning(
                "Timeout de {Timeout:0}s alcanzado: se abortó la conexión con BackendApi de forma abrupta " +
                "(el proceso puede seguir corriendo del lado del servidor). Elapsed={Elapsed:0.0}s",
                timeout.TotalSeconds, stopwatch.Elapsed.TotalSeconds);

            return StatusCode(StatusCodes.Status504GatewayTimeout, new
            {
                message = $"La conexión con BackendApi se canceló por timeout ({timeout.TotalSeconds:0}s).",
                elapsedSeconds = stopwatch.Elapsed.TotalSeconds
            });
        }
    }
}
