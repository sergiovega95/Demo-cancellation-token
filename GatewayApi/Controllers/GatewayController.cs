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
    public Task<IActionResult> CallBackend() => InvocarBackendConTimeoutAsync("api/process/long-task");

    // Invocar desde Postman: GET /api/gateway/call-backend-transaccion
    // Llama al endpoint que simula el INSERT en 3 tablas + COMMIT lento en BackendApi.
    [HttpGet("call-backend-transaccion")]
    public Task<IActionResult> CallBackendTransaccion() => InvocarBackendConTimeoutAsync("api/process/transaccion");

    private async Task<IActionResult> InvocarBackendConTimeoutAsync(string ruta)
    {
        var httpClient = _httpClientFactory.CreateClient("BackendApi");

        // Timeout propio de 15s para la llamada al BackendApi: al vencer, se cancela
        // el CancellationToken y HttpClient aborta la conexión de forma abrupta.
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        _logger.LogInformation("Invocando a BackendApi ({Ruta}). Timeout configurado en 15s.", ruta);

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
                "Timeout de 15s alcanzado: se abortó la conexión con BackendApi de forma abrupta " +
                "(el proceso puede seguir corriendo del lado del servidor). Elapsed={Elapsed:0.0}s",
                stopwatch.Elapsed.TotalSeconds);

            return StatusCode(StatusCodes.Status504GatewayTimeout, new
            {
                message = "La conexión con BackendApi se canceló por timeout (15s).",
                elapsedSeconds = stopwatch.Elapsed.TotalSeconds
            });
        }
    }
}
