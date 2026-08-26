using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;

namespace BackendApi.Controllers;

[ApiController]
[Route("api/[controller]")]
public class ProcessController : ControllerBase
{
    private readonly ILogger<ProcessController> _logger;
    private readonly string _connectionString;

    public ProcessController(ILogger<ProcessController> logger, IConfiguration configuration)
    {
        _logger = logger;
        _connectionString = configuration.GetConnectionString("CancellationDemoDb")
            ?? throw new InvalidOperationException("Falta la cadena de conexión 'CancellationDemoDb' en appsettings.json.");
    }

    // Tarea "larga" (30s) para que el timeout de 15s del GatewayApi la interrumpa a mitad de camino.
    // El mismo CancellationToken de la petición se reparte a varios sub-procesos que corren en paralelo,
    // para mostrar cómo un único token propaga la cancelación a todos ellos.
    [HttpGet("long-task")]
    public async Task<IActionResult> LongTask(CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid().ToString()[..8];

        _logger.LogInformation(
            "[{RequestId}] Petición recibida. CanBeCanceled={CanBeCanceled} IsCancellationRequested={IsCancellationRequested}",
            requestId, cancellationToken.CanBeCanceled, cancellationToken.IsCancellationRequested);

        if (cancellationToken.IsCancellationRequested)
        {
            Console.WriteLine("transacción cancelada por el cliente");
        }

        // Se dispara una sola vez, en cuanto el token se cancela (venga de donde venga: timeout del
        // Gateway, cierre de Postman, etc.). Aquí es donde "te enteras" de que el usuario canceló.
        using var registration = cancellationToken.Register(() =>
            _logger.LogWarning(
                "[{RequestId}] >>> El usuario/cliente CANCELÓ la operación: CancellationToken.IsCancellationRequested=True <<<",
                requestId));

        try
        {
            // El MISMO token se pasa a los tres procesos: al cancelarse, los tres lo detectan.
            await Task.WhenAll(
                EjecutarProcesoAsync(requestId, "Proceso-A (validación)", 30, cancellationToken),
                EjecutarProcesoAsync(requestId, "Proceso-B (cálculo)", 30, cancellationToken),
                EjecutarProcesoAsync(requestId, "Proceso-C (persistencia)", 30, cancellationToken));
        }
        catch (OperationCanceledException)
        {
            _logger.LogError(
                "[{RequestId}] La petición se canceló: al menos uno de los procesos detuvo su ejecución por el CancellationToken.",
                requestId);

            // Flujo alterno cuando detectamos la cancelación (p. ej. validar/limpiar en base de datos).
            // OJO: el cancellationToken original ya quedó cancelado para siempre, así que NO se reutiliza
            // aquí; se usa un token propio para que esta compensación sí pueda completarse.
            await EjecutarValidacionesPorCancelacionAsync(requestId);

            throw;
        }

        _logger.LogInformation("[{RequestId}] Los 3 procesos completaron SIN cancelación.", requestId);
        return Ok(new { requestId, message = "Todos los procesos completados" });
    }

    // Simula ir a la base de datos a validar/limpiar el estado que quedó a medias por la cancelación.
    private async Task EjecutarValidacionesPorCancelacionAsync(string requestId)
    {
        _logger.LogWarning("[{RequestId}] Flujo alterno: iniciando validaciones en base de datos por cancelación...", requestId);

        using var compensationCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2), compensationCts.Token); // aquí iría, p. ej., un UPDATE/SELECT real

            _logger.LogWarning(
                "[{RequestId}] Flujo alterno: se registró en base de datos que la operación quedó CANCELADA.",
                requestId);
        }
        catch (OperationCanceledException)
        {
            _logger.LogError(
                "[{RequestId}] Flujo alterno: la propia validación en base de datos se canceló (timeout de 5s).",
                requestId);
        }
    }

    private async Task EjecutarProcesoAsync(string requestId, string nombreProceso, int totalSeconds, CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "[{RequestId}] {Proceso} iniciado. IsCancellationRequested={IsCancellationRequested}",
            requestId, nombreProceso, cancellationToken.IsCancellationRequested);

        var elapsed = 0;
        try
        {
            for (elapsed = 1; elapsed <= totalSeconds; elapsed++)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);

                _logger.LogInformation(
                    "[{RequestId}] {Proceso}: {Elapsed}s/{Total}s. IsCancellationRequested={IsCancellationRequested}",
                    requestId, nombreProceso, elapsed, totalSeconds, cancellationToken.IsCancellationRequested);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning(
                "[{RequestId}] {Proceso} CANCELADO en el segundo {Elapsed}: el CancellationToken recibido se canceló.",
                requestId, nombreProceso, elapsed);
            throw;
        }

        _logger.LogInformation("[{RequestId}] {Proceso} completado sin cancelación ({Total}s).", requestId, nombreProceso, totalSeconds);
    }

    // ---------------------------------------------------------------------------------------------
    // Transacción real contra SQL Server (ADO.NET): INSERT en Clientes -> Pedidos -> PedidoDetalle,
    // dentro de una única transacción. El parámetro "escenario" controla qué le pasa a esa
    // transacción, para poder probar los 3 casos desde el GatewayController:
    //   - exitosa: INSERT + COMMIT normal, sin demoras.
    //   - error:   tras insertar, se fuerza un error real de SQL Server -> ROLLBACK nativo.
    //   - timeout (default): el COMMIT se retrasa 20s (más que los 15s de paciencia del Gateway)
    //     para observar qué pasa cuando el cliente se cansa de esperar ANTES de que la
    //     transacción se confirme.
    // ---------------------------------------------------------------------------------------------
    [HttpGet("transaccion")]
    public async Task<IActionResult> EjecutarTransaccionAsync(
        CancellationToken cancellationToken, [FromQuery] string escenario = "timeout")
    {
        var requestId = Guid.NewGuid().ToString()[..8];

        _logger.LogInformation(
            "[{RequestId}] Petición recibida para insertar transacción en SQL Server. Escenario={Escenario}",
            requestId, escenario);

        using var registration = cancellationToken.Register(() =>
            _logger.LogWarning(
                "[{RequestId}] >>> El cliente se cansó de esperar / canceló la conexión (CancellationToken cancelado) <<<",
                requestId));

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        var dbTransaction = await connection.BeginTransactionAsync(cancellationToken);
        var transaction = (SqlTransaction)dbTransaction;
        await using var _ = transaction;

        int clienteId;
        int pedidoId;
        try
        {
            _logger.LogInformation("[{RequestId}] BEGIN TRANSACTION", requestId);

            // Los INSERT sí respetan el token: si el cliente se cansa antes de llegar al COMMIT,
            // este bloque se corta con OperationCanceledException.
            clienteId = await InsertarClienteAsync(connection, transaction, requestId, cancellationToken);
            pedidoId = await InsertarPedidoAsync(connection, transaction, requestId, clienteId, cancellationToken);
            await InsertarDetalleAsync(connection, transaction, requestId, pedidoId, cancellationToken);

            if (string.Equals(escenario, "error", StringComparison.OrdinalIgnoreCase))
            {
                // Escenario 2: forzamos un error real DENTRO de SQL Server después de insertar,
                // para demostrar que el ROLLBACK nativo deshace todo lo insertado en la transacción.
                await ForzarErrorSqlAsync(connection, transaction, requestId, cancellationToken);
            }
            else if (string.Equals(escenario, "exitosa", StringComparison.OrdinalIgnoreCase))
            {
                // Escenario 1: transacción normal, sin demoras artificiales.
                _logger.LogInformation(
                    "[{RequestId}] Filas insertadas (ClienteId={ClienteId}, PedidoId={PedidoId}). Confirmando COMMIT " +
                    "sin demoras (escenario exitoso)...",
                    requestId, clienteId, pedidoId);
            }
            else
            {
                // Escenario 3 (default): commit lento para que el cliente se canse de esperar.
                _logger.LogInformation(
                    "[{RequestId}] Filas insertadas (ClienteId={ClienteId}, PedidoId={PedidoId}). Retrasando el COMMIT " +
                    "20s para simular una confirmación lenta...",
                    requestId, clienteId, pedidoId);

                // A propósito NO se usa el cancellationToken original aquí: representa el tiempo que
                // la base de datos tarda en confirmar la transacción, algo que ya no se puede cancelar
                // desde el cliente una vez que el COMMIT está en curso.
                await Task.Delay(TimeSpan.FromSeconds(20));
            }

            await transaction.CommitAsync(CancellationToken.None);
            _logger.LogInformation("[{RequestId}] COMMIT aplicado en SQL Server.", requestId);
        }
        catch (Exception ex)
        {
            // Cualquier falla ANTES o DURANTE el commit (cancelación en un INSERT, error de SQL Server,
            // pérdida de conexión, etc.) dispara el ROLLBACK nativo de la transacción: como nunca llegó
            // a confirmarse, no hace falta compensación manual, la propia base de datos deshace todo.
            _logger.LogError(
                ex,
                "[{RequestId}] La transacción falló antes de confirmarse ({Motivo}): se hace ROLLBACK nativo de SQL Server.",
                requestId, ex is OperationCanceledException ? "cliente canceló" : "error en la transacción");

            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }

        // A partir de aquí el COMMIT ya se confirmó sin errores: la única razón para "deshacer" es que
        // el cliente se haya cansado de esperar mientras tanto, y eso ya no lo arregla un ROLLBACK
        // (la transacción ya no existe), así que se compensa a mano con DELETE.
        if (cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                "[{RequestId}] El cliente ya se había cansado de esperar, pero el COMMIT se completó de todas formas " +
                "en SQL Server. Ejecutando operaciones inversas (compensación) sobre las filas insertadas...",
                requestId);

            await CompensarTransaccionAsync(requestId);

            // Nota: para este punto la conexión con el cliente original probablemente ya está cerrada;
            // esta respuesta no llega a nadie, pero el flujo sigue para dejar la base de datos consistente.
            return StatusCode(410, new
            {
                requestId,
                message = "Commit aplicado tras el abandono del cliente; se ejecutó la compensación en la base de datos."
            });
        }

        _logger.LogInformation("[{RequestId}] COMMIT exitoso y el cliente seguía esperando. Transacción OK.", requestId);
        return Ok(new { requestId, message = "Transacción completada", clienteId, pedidoId });
    }

    private async Task<int> InsertarClienteAsync(
        SqlConnection connection, SqlTransaction transaction, string requestId, CancellationToken cancellationToken)
    {
        const string sql = "INSERT INTO dbo.Clientes (RequestId, Nombre) OUTPUT INSERTED.Id VALUES (@RequestId, @Nombre);";

        await using var cmd = new SqlCommand(sql, connection, transaction);
        cmd.Parameters.AddWithValue("@RequestId", requestId);
        cmd.Parameters.AddWithValue("@Nombre", $"Cliente-{requestId}");

        var id = (int)(await cmd.ExecuteScalarAsync(cancellationToken))!;
        _logger.LogInformation("[{RequestId}] INSERT INTO Clientes -> Id={ClienteId}", requestId, id);
        return id;
    }

    private async Task<int> InsertarPedidoAsync(
        SqlConnection connection, SqlTransaction transaction, string requestId, int clienteId, CancellationToken cancellationToken)
    {
        const string sql = "INSERT INTO dbo.Pedidos (RequestId, ClienteId) OUTPUT INSERTED.Id VALUES (@RequestId, @ClienteId);";

        await using var cmd = new SqlCommand(sql, connection, transaction);
        cmd.Parameters.AddWithValue("@RequestId", requestId);
        cmd.Parameters.AddWithValue("@ClienteId", clienteId);

        var id = (int)(await cmd.ExecuteScalarAsync(cancellationToken))!;
        _logger.LogInformation("[{RequestId}] INSERT INTO Pedidos -> Id={PedidoId} (ClienteId={ClienteId})", requestId, id, clienteId);
        return id;
    }

    private async Task InsertarDetalleAsync(
        SqlConnection connection, SqlTransaction transaction, string requestId, int pedidoId, CancellationToken cancellationToken)
    {
        const string sql =
            "INSERT INTO dbo.PedidoDetalle (RequestId, PedidoId, Producto, Cantidad) VALUES (@RequestId, @PedidoId, @Producto, @Cantidad);";

        await using var cmd = new SqlCommand(sql, connection, transaction);
        cmd.Parameters.AddWithValue("@RequestId", requestId);
        cmd.Parameters.AddWithValue("@PedidoId", pedidoId);
        cmd.Parameters.AddWithValue("@Producto", "Producto-Demo");
        cmd.Parameters.AddWithValue("@Cantidad", 1);

        await cmd.ExecuteNonQueryAsync(cancellationToken);
        _logger.LogInformation("[{RequestId}] INSERT INTO PedidoDetalle OK (PedidoId={PedidoId})", requestId, pedidoId);
    }

    // Escenario 2: dispara a propósito un error real dentro de SQL Server (dentro de la transacción
    // ya abierta), para que el catch de EjecutarTransaccionAsync haga el ROLLBACK nativo.
    private async Task ForzarErrorSqlAsync(
        SqlConnection connection, SqlTransaction transaction, string requestId, CancellationToken cancellationToken)
    {
        _logger.LogWarning("[{RequestId}] Forzando un error real de SQL Server a propósito (escenario de prueba)...", requestId);

        const string sql = "RAISERROR('Error de negocio simulado: validación fallida en SQL Server.', 16, 1);";
        await using var cmd = new SqlCommand(sql, connection, transaction);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    // Deshace en SQL Server lo que ya se había confirmado (COMMIT) cuando el cliente ya se había ido.
    // Usa su propia conexión/transacción, independiente de la que ya se cerró con el commit anterior.
    private async Task CompensarTransaccionAsync(string requestId)
    {
        _logger.LogWarning(
            "[{RequestId}] Iniciando compensación real en SQL Server: DELETE de las filas insertadas (rollback manual)...",
            requestId);

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(CancellationToken.None);

        var dbTransaction = await connection.BeginTransactionAsync(CancellationToken.None);
        var transaction = (SqlTransaction)dbTransaction;
        await using var _ = transaction;

        try
        {
            // Orden inverso al de inserción, por integridad referencial.
            var detalles = await EjecutarDeleteCompensacionAsync(connection, transaction, "PedidoDetalle", requestId);
            var pedidos = await EjecutarDeleteCompensacionAsync(connection, transaction, "Pedidos", requestId);
            var clientes = await EjecutarDeleteCompensacionAsync(connection, transaction, "Clientes", requestId);

            await transaction.CommitAsync(CancellationToken.None);

            _logger.LogWarning(
                "[{RequestId}] Compensación completada: {Detalles} fila(s) de PedidoDetalle, {Pedidos} de Pedidos y " +
                "{Clientes} de Clientes eliminadas. La base de datos quedó consistente.",
                requestId, detalles, pedidos, clientes);
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            _logger.LogError(ex, "[{RequestId}] Falló la compensación en SQL Server; requiere intervención manual.", requestId);
        }
    }

    private async Task<int> EjecutarDeleteCompensacionAsync(
        SqlConnection connection, SqlTransaction transaction, string tabla, string requestId)
    {
        var sql = tabla switch
        {
            "PedidoDetalle" => "DELETE FROM dbo.PedidoDetalle WHERE RequestId = @RequestId;",
            "Pedidos" => "DELETE FROM dbo.Pedidos WHERE RequestId = @RequestId;",
            "Clientes" => "DELETE FROM dbo.Clientes WHERE RequestId = @RequestId;",
            _ => throw new ArgumentOutOfRangeException(nameof(tabla), tabla, "Tabla de compensación no reconocida.")
        };

        await using var cmd = new SqlCommand(sql, connection, transaction);
        cmd.Parameters.AddWithValue("@RequestId", requestId);

        var filas = await cmd.ExecuteNonQueryAsync(CancellationToken.None);
        _logger.LogWarning("[{RequestId}] DELETE FROM {Tabla} -> {Filas} fila(s) eliminada(s)", requestId, tabla, filas);
        return filas;
    }
}
