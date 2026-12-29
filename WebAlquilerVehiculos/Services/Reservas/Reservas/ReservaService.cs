using APIAlquilerVehiculos.Dtos.Email;
using APIAlquilerVehiculos.DTOs.Pagos;
using APIAlquilerVehiculos.Entities.Cassandra;
using APIAlquilerVehiculos.Errors.Common;
using APIAlquilerVehiculos.Errors.Reservas;
using APIAlquilerVehiculos.Extensions;
using APIAlquilerVehiculos.Models.Enums;
using APIAlquilerVehiculos.Models.Reservas;
using APIAlquilerVehiculos.Models.Usuarios;
using APIAlquilerVehiculos.Repositories.Clientes;
using APIAlquilerVehiculos.Repositories.Vehiculos;
using APIAlquilerVehiculos.Services.Cassandra;
using APIAlquilerVehiculos.Services.Email;
using APIAlquilerVehiculos.Services.Pagos;
using APIAlquilerVehiculos.Services.Usuarios;
using CSharpFunctionalExtensions;
using System.Net;
using APIAlquilerVehiculos.storage;
using APIAlquilerVehiculos.Errors;
using APIAlquilerVehiculos.Errors.Vehiculo;
using APIAlquilerVehiculos.Models;
using Microsoft.EntityFrameworkCore.Metadata.Internal;
using System.Net.Mail;

namespace APIAlquilerVehiculos.Services.Reservas;

/// <summary>
/// Implementación de <see cref="IReservaService"/> para gestionar las reservas.
/// </summary>
public class ReservaService(
    IReservaRepository _repository,
    ILogger<ReservaService> _logger,
    IUnitOfWork _unitOfWork,
    ILineaReservaService _lineaService,
    ILineaReservaFactory _lineaReservaFactory,
    IDisponibilidadService _disponibilidadService,
    IVehiculosRepository _vehiculoRepository,
    IClienteRepository _clienteRepository,
    IncidenciaService _incidenciaService,
    IRecargoRepository _recargoRepository,
    INotificationService _notificationService,
    IReservaEventoService _reservaEventoService,
    INotificationEmailService _notificationEmailService,
    IUsuarioService _usuarioService,
    IPagoService _pagoService,
    IFacturaService _facturaService,
    IStorageService _storageService
) : IReservaService
{
    // =========================================================
    // CREATE
    // =========================================================

    
    /// <inheritdoc cref="IReservaService.CreateReservaAsync(ReservaCreateRequestDto, long, CancellationToken)"/>
    
    public async Task<Result<ReservaDto, DomainError>> CreateReservaAsync(ReservaCreateRequestDto reserva, long TrabajadorId, CancellationToken ct = default)
    {
        var disponibilidad = await _disponibilidadService.EstaDisponibleAsync(
                reserva.VehiculoId!,
                reserva.FechaRecogida,
                reserva.FechaDevolucion,
                ct: ct);
        if (disponibilidad.IsFailure)
        {
            return Result.Failure<ReservaDto, DomainError>(disponibilidad.Error);
        }
        if(disponibilidad.Value.Estado == EstadoEnum.EnMantenimiento || disponibilidad.Value.Estado == EstadoEnum.Retirado)
        {
            return Result.Failure<ReservaDto, DomainError>(VehiculoErrors.TransicionEstadoNoValida(disponibilidad.Value.Estado, EstadoEnum.EnAlquiler));
        }
        return await CreateReservaAsync(reserva, TrabajadorId, disponibilidad.Value, ct);
    }
    public async Task<Result<ReservaDto, DomainError>> CreateReservaAsync(ReservaCreateByCategoryRequestDto reserva, long TrabajadorId, CancellationToken ct = default)
    {
        var todos = await _disponibilidadService.GetVehiculosDisponiblesPorCategoriaAsync(
                reserva.Categoria,
                reserva.FechaRecogida,
                reserva.FechaDevolucion,
                ct: ct);
        if (todos.Value.Count < 1)
        {
            return Result.Failure<ReservaDto, DomainError>(NotFoundError.FromResource("Vehículo", reserva.Categoria.ToString()));
        }
        var disponibilidad = todos.Value.First();
        if(disponibilidad.Estado == EstadoEnum.EnMantenimiento || disponibilidad.Estado == EstadoEnum.Retirado)
        {
            return Result.Failure<ReservaDto, DomainError>(VehiculoErrors.TransicionEstadoNoValida(disponibilidad.Estado, EstadoEnum.EnAlquiler));
        }
        var nuevaReserva = new ReservaCreateRequestDto(reserva.ClienteId, disponibilidad.Id!, reserva.FechaRecogida, reserva.FechaDevolucion, reserva.Lineas);
        return await CreateReservaAsync(nuevaReserva, TrabajadorId, disponibilidad, ct);

    }
    /// <summary>
    /// Metodo reutilizable que permite comprobar la fecha de recogida y si se es
    /// mayor de edad
    /// </summary>
    /// <param name="fechaRecogida">Fecha de recogida del vehículo</param>
    /// <param name="fechaDevolucion">Fecha de devolución del vehículo</param>
    /// <param name="Cliente">Cliente con usuario</param>
    /// <param name="oficina">Oficina con la fecha</param>
    /// <returns></returns>
    private async Task<Result<bool, DomainError>> CheckDates(DateTime fechaRecogida, DateTime fechaDevolucion, Cliente Cliente, Oficina oficina)
    {
        // RF-13: la edad se evalúa el día de la recogida, no el día de la reserva.
        // Un cliente de 17 años puede reservar si cumple 18 antes de recoger el vehículo.
        if (!Cliente.EsMayorDeEdadEnFecha(fechaRecogida))
            return Result.Failure<bool, DomainError>(
                ReservaErrors.EdadInsuficienteEnRecogida()); 
        
        // Comprobamos que las fechas estén dentro del horario de atención
        if (!oficina.EstaDentroDelHorario(fechaRecogida) ||
            !oficina.EstaDentroDelHorario(fechaDevolucion))
            return Result.Failure<bool, DomainError>(
                ReservaErrors.HorarioNoValido());
            return Result.Success<bool, DomainError>(true);
    }
    /// <summary>
    /// Aquí se hace todo lo relacionado con el crear las lineas y calcular la reserva
    /// además de crear la propia dicha.
    /// El flujo es
    /// 1. Se crean las lineas
    /// 2. Se calcula la fecha de expiración de pago y se crea el pago
    /// 3. Se le asigna el nuevo id de la reserva a las lineas
    /// </summary>
    /// <param name="reservaTS"></param>
    /// <param name="reserva"></param>
    /// <param name="cliente"></param>
    /// <param name="vehiculo"></param>
    /// <param name="fechaRecogida"></param>
    /// <param name="fechaDevolucion"></param>
    /// <param name="ct"></param>
    /// <returns></returns>
    private async Task<Result<Reserva, DomainError>> CreateAndCalculateReserve(
        Reserva reservaTS, 
        ReservaCreateRequestDto reserva, 
        Cliente cliente, Models.Vehiculo vehiculo, 
        DateTime fechaRecogida,
        DateTime fechaDevolucion,
        CancellationToken ct)
    {
        // Asignar las fechas formateadas
        reservaTS.FechaRecogida = fechaRecogida;
        reservaTS.FechaDevolucion = fechaDevolucion;
        // Generamos las líneas de la reserva
            var lineasFactorizadas = await FactorizarLineas(
                reserva.Lineas,
                vehiculo,
                Reserva.CalcularDiasAlquiler(fechaRecogida, fechaDevolucion),
                cliente,
                reservaTS.FechaDevolucion,
                ct);
            // Si algo sale mal
            if (lineasFactorizadas.IsFailure)
            {
                return Result.Failure<Reserva, DomainError>(lineasFactorizadas.Error);
            }
            // fecha en la que caduca el pago: dentro de 30 minutos
            reservaTS.FechaCreacion = DateTime.UtcNow; // Fecha de creación
            reservaTS.FechaExpiracionPago = DateTime.UtcNow.AddMinutes(30); // RF - 38 - CADUCIDAD
            // Creamos la reserva 
            reservaTS = await _repository.CreateAsync(reservaTS, ct);
            // Asociamos las líneas a la reserva creada
            lineasFactorizadas.Value.ForEach(l => l.ReservaId = reservaTS.Id);
            // Guardamos las líneas de la reserva
            var lineasCreadas = await _lineaService.CreateLineasReservaAsync(
                lineasFactorizadas.Value,
                reservaTS.CalcularDiasAlquiler(),
                ct);

            if (lineasCreadas.IsFailure) return Result.Failure<Reserva, DomainError>(lineasCreadas.Error);
            // Calculamos el precio total de la reserva
            reservaTS.PrecioTotal = _lineaService.CalculateTotalByLineas(lineasCreadas.Value);
            // Asociamos las líneas y devolvemos el resultado
            reservaTS.Lineas = lineasCreadas.Value;
            return Result.Success<Reserva, DomainError>(reservaTS);
    }
    /// <summary>
    /// Lo separe por etapas, así es más reutilizable y cumplo con los requisitos
    /// de Jose luis
    /// </summary>
    /// <summary>
    /// Crea una reserva realizando las validaciones necesarias, gestionando la transacción
    /// y ejecutando posteriormente las operaciones relacionadas con la notificación.
    /// </summary>
    /// <param name="reserva">Datos necesarios para crear la reserva.</param>
    /// <param name="TrabajadorId">Identificador del trabajador que gestiona la reserva.</param>
    /// <param name="disponibilidad">Vehículo previamente seleccionado y disponible.</param>
    /// <param name="ct">Token de cancelación de la operación.</param>
    /// <returns>Resultado con la reserva creada o el error de dominio correspondiente.</returns>
    private async Task<Result<ReservaDto, DomainError>> CreateReservaAsync(
        ReservaCreateRequestDto reserva,
        long TrabajadorId,
        Models.Vehiculo disponibilidad,
        CancellationToken ct = default)
    {
        // ====================================
        // 1. Conversión de fechas a UTC
        // ====================================
        _logger.LogDebug("[SERVICE-CREATE] Intentando crear una reserva.");

        // Convertimos las fechas recibidas en horario de Madrid a UTC
        // para mantener la coherencia temporal en el almacenamiento.
        var fechaRecogidaUtc = reserva.FechaRecogida.ConvertirMadridAUtc();
        var fechaDevolucionUtc = reserva.FechaDevolucion.ConvertirMadridAUtc();

        // ====================================
        // 2. Obtención del cliente y la oficina
        // ====================================
        var cliente = await _clienteRepository.FindByUserId(
            reserva.ClienteId, ct);
        if (cliente is null)
            return Result.Failure<ReservaDto, DomainError>(
                NotFoundError.FromResource(
                    "Cliente", reserva.ClienteId.ToString()));
        // Obtenemos la oficina para comprobar sus horarios de atención.
        // TODO: Obtener la oficina correspondiente en lugar de utilizar el ID 1.
        var oficina = await _repository.GetOficinaById(1, ct);
        if (oficina is null)
            return Result.Failure<ReservaDto, DomainError>(
                NotFoundError.FromResource("Oficina", "1"));

        // ====================================
        // 3. Validación de fechas y requisitos del cliente
        // ====================================
        // RF-13: la edad del cliente se comprueba en la fecha de recogida,
        // no en la fecha en la que realiza la reserva.
        var fechaResponse = await CheckDates(fechaRecogidaUtc, fechaDevolucionUtc, cliente, oficina);
        if (fechaResponse.IsFailure) return Result.Failure<ReservaDto, DomainError>(fechaResponse.Error);
        // ====================================
        // 4. Preparación de la reserva e inicio de la transacción
        // ====================================
        var reservaTS = reserva.ToEntity(TrabajadorId);
        Reserva reservaCreada;
        var vehiculo = disponibilidad;
        await _unitOfWork.BeginTransactionAsync(ct);
        try
        {
            // ====================================
            // 5. Bloqueo del vehículo y creación de la reserva
            // ====================================
            await _vehiculoRepository.BloquearVehiculoAsync(
                reserva.VehiculoId!, ct);
            // Asociamos la categoría del vehículo a la reserva.
            reservaTS.Categoria = vehiculo.categoria;
            // Creamos la reserva y sus líneas, calculando los importes
            // correspondientes a partir de los datos recibidos.
            var responseCreateReserve = await CreateAndCalculateReserve(reservaTS, reserva, cliente, vehiculo, fechaRecogidaUtc, fechaDevolucionUtc, ct);
            if (responseCreateReserve.IsFailure)
            {
                await _unitOfWork.RollbackTransactionAsync(ct);
                return Result.Failure<ReservaDto, DomainError>(responseCreateReserve.Error);
            }
            reservaCreada = responseCreateReserve.Value;
            // ====================================
            // 6. Crear el pago
            // ====================================
            var pagoResponse = await _pagoService.CrearPagoAsync(reservaTS.Id, reservaTS.PrecioTotal, TipoOperacionPago.PagoInicial);
            if (pagoResponse.IsFailure)
            {
                await _unitOfWork.RollbackTransactionAsync(ct);
                return Result.Failure<ReservaDto, DomainError>(pagoResponse.Error);
            }
            // ====================================
            // 7. Actualización del vehículo y confirmación
            // ====================================
            vehiculo.Estado = EstadoEnum.Reservado;
            // Guardamos todos los cambios pendientes y confirmamos
            // la transacción de PostgreSQL.
            await _unitOfWork.SaveChangesAsync(ct);
            await _unitOfWork.CommitTransactionAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[SERVICE-CREATE] Error durante la transacción de creación de reserva.");
            await _unitOfWork.RollbackTransactionAsync(ct);
            throw;
        }
        // ====================================
        // 8. Generación y almacenamiento de la factura
        // ====================================
        // La reserva ya está confirmada en la base de datos.
        // Generamos su factura en formato PDF y la almacenamos.
        var factura = _facturaService.GenerarFacturaPdf(reservaCreada);
        await _storageService.SaveBytesAsync(factura, $"{reservaCreada.CodigoRefencia}.pdf", "facturas");
        // ====================================
        // 9. Ejecución de eventos y notificaciones
        // ====================================
        await NotificarByEmailCambioEstadoAsync(reservaCreada, reservaCreada.Estado, ct, Attachment: factura, AttachmentFileName: $"{reservaCreada.CodigoRefencia}.pdf");
        await CassandraEvents(reservaCreada, vehiculo, "ReservaCreada");
        await SignalREvents(reservaCreada, cliente, "ReservaCreada", "Tienes una nueva reserva pendiente de pago.",
            new
            {
                reservaCreada.FechaRecogida,
                reservaCreada.FechaDevolucion,
                vehiculo.Matricula,
                reservaCreada.Estado
            });
        // ====================================
        // 10. Devolución del resultado
        // ====================================
        var dto = reservaCreada.ToDto();
        return Result.Success<ReservaDto, DomainError>(dto)
            .Tap(_ => _logger.LogInformation("[SERVICE-CREATE] Reserva creada correctamente con ID {Id} y código {Codigo}.", dto.Id, dto.CodigoRefencia));
    }
    /// <summary>
    /// Ejecución de los eventos de cassandra y envio de notificación por websocket y email
    /// </summary>
    private async Task CassandraEvents(
        Reserva reserva,
        Models.Vehiculo vehiculo,
        string tipoEvento)
    {
        var evento = new ReservaEvento
        {
            EventoId = Guid.NewGuid(),
            ReservaId = reserva.Id,
            CodigoReferencia = reserva.CodigoRefencia ?? string.Empty,
            TipoEvento = tipoEvento,
            FechaEvento = DateTime.UtcNow,
            VehiculoId = vehiculo.Id!,
            Modelo = vehiculo.Modelo,
            Categoria = vehiculo.categoria.ToString(),
            Polizas = reserva.Lineas
                .Where(l => l.Tipo == TipoLinea.Poliza)
                .Select(l => l.Concepto)
                .ToList(),
            FechaRecogida = reserva.FechaRecogida,
            FechaDevolucion = reserva.FechaDevolucion
        };
        try
        {
            await _reservaEventoService.RegistrarEventoAsync(evento);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error ejecutando las tareas secundarias de la reserva {ReservaId}", reserva.Id);
        }
    }
    /// <summary>
    /// Reutilizable para el envio de noificaciones por signal r
    /// </summary>
    private async Task SignalREvents(
        Reserva reserva,
        Cliente cliente,
        string notificationAction,
        string notificationMenssage,
        object data)
    {

        var notificacion = new ResourceNotification<object>
        {
            Resource = "Reserva",
            Action = notificationAction,
            ResourceId = reserva.CodigoRefencia!,
            Message = notificationMenssage,
            Data = data,
            CreatedAt = reserva.FechaCreacion
        };
        try
        {
            await _notificationService.NotifyUserAsync(cliente.IdUsuario.ToString(), notificacion);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error ejecutando la notificación por websocket de la reserva {ReservaId}", reserva.Id);
        }
    }

    /// <summary>
    /// Genera las líneas de reserva a partir de los datos recibidos, incluyendo la línea correspondiente al vehículo.
    /// </summary>
    /// <param name="lineas">Líneas adicionales solicitadas para la reserva.</param>
    /// <param name="vehiculo">Vehículo asociado a la reserva.</param>
    /// <param name="dias">Número de días de alquiler.</param>
    /// <param name="ct">Token para cancelar la operación.</param>
    /// <returns>Resultado con las líneas generadas o un error de dominio.</returns>
    private async Task<Result<List<LineaReserva>, DomainError>> FactorizarLineas(
        List<LineaReservaCreateRequestDto> lineas,
        Models.Vehiculo vehiculo,
        int dias,
        Cliente cliente,
        DateTime fechaRecogida,
        CancellationToken ct = default)
    {
        var lineasFd = new List<LineaReserva>
        {
            CrearLineaVehiculo(vehiculo, dias)
        };
        // RF-13: el recargo de conductor joven se decide por la edad del cliente
        // el día de la recogida. Si tiene menos de 25 ese día, el recargo se aplica
        // a TODO el alquiler aunque cumpla 25 años durante él.
        // Ejemplo numérico: vehículo a 80 €/día durante 3 días y cliente de 24 años
        // en la recogida que cumple 25 el segundo día:
        //   Vehículo:        80 € × 3 días        = 240,00 €
        //   Recargo joven:   80 € × 25 % × 3 días =  60,00 €
        //   Total:                                = 300,00 €
        if (cliente.CalcularEdadEnFecha(fechaRecogida) < 25)
        {
            var lj = await CrearLineaJoven(vehiculo.precioPorDia, dias, ct);
            lineasFd.Add(lj);
        }
        foreach (var linea in lineas)
        {   
            // como las lineas de vehículo y recargo por jogen las hacemo nosotros las sltamos
            if(linea.Tipo == TipoLinea.Vehiculo)
                continue;
            if(linea.Tipo == TipoLinea.Recargo && linea.TipoId == 1)
                continue;
            
            var resultado = await _lineaReservaFactory.CreateAsync(
                linea,
                ct);

            if (resultado.IsFailure)
            {
                return Result.Failure<List<LineaReserva>, DomainError>(
                    resultado.Error);
            }
            // si el tipo de precio es diario la cantidad que se le pasó es indiferentes y se hace
            // a partir de la cantidad de días
            if(resultado.Value.TipoPrecio == TipoPrecio.Diario) resultado.Value.Cantidad = dias;
            lineasFd.Add(resultado.Value);
        }

        return Result.Success<List<LineaReserva>, DomainError>(lineasFd);
    }
    /// <summary>
    /// Crea la línea correspondiente al alquiler del vehículo.
    /// </summary>
    /// <param name="vehiculo">Vehículo asociado a la reserva.</param>
    /// <param name="dias">Número de días de alquiler.</param>
    /// <returns>Línea de reserva con el precio diario del vehículo.</returns>
    private static LineaReserva CrearLineaVehiculo(
        Models.Vehiculo vehiculo,
        int dias)
    {
        return new LineaReserva
        {
            Tipo = TipoLinea.Vehiculo,
            Concepto = "Vehiculo con id" + vehiculo.Id,
            Cantidad = dias,
            PrecioUnitario = vehiculo.precioPorDia,
            TipoPrecio = TipoPrecio.Diario
        };
    }
    private async Task<LineaReserva> CrearLineaJoven(
        decimal precioVehículo,
        int dias,
        CancellationToken ct = default)
    {
        var recargo = await _recargoRepository.GetByIdAsync(1, ct);

        return new LineaReserva
        {
            Tipo = TipoLinea.Recargo,
            Concepto = recargo?.Nombre ?? "Recargo conductor joven",
            Cantidad = dias,
            PrecioUnitario = recargo is not null 
                ?precioVehículo*(recargo!.Importe/100) // El importe es realmente el porcentaje que se le aplica al precio
                :precioVehículo*0.25m, // por ejemplo si el precio es 80 sería. 80*0.25 = 20 €
            TipoPrecio = recargo?.TipoPrecio ?? TipoPrecio.Diario // el precio se define como diario, ya que es un importe que aumente un 25% (por ejemplo) al precio del vehículo
            // y el precio del vehículo se calcula por el número de días
        };
    }


    // =========================================================
    // READ
    // =========================================================

    /// <inheritdoc cref="IReservaService.GetReservaByIdAsync(long, CancellationToken)"/>
    public async Task<Result<ReservaDto, DomainError>> GetReservaByIdAsync(
        long id,
        CancellationToken ct = default)
    {
        _logger.LogDebug(
            "[SERVICE-GET] Buscando reserva con ID {Id}.",
            id);

        var response = await _repository.GetByIdAsync(id, ct);

        if (response is null)
        {
            return Result.Failure<ReservaDto, DomainError>(
                    ReservaErrors.NotFound(id))
                .Tap(_ => _logger.LogWarning(
                    "[SERVICE-GET] No se encontró la reserva con ID {Id}.",
                    id));
        }

        return Result.Success<ReservaDto, DomainError>(response.ToDto())
            .Tap(r => _logger.LogInformation(
                "[SERVICE-GET] Reserva {Codigo} recuperada correctamente.",
                r.CodigoRefencia));
    }
    /// <inheritdoc cref="IReservaService.GetReservaByIdAsync(long, CancellationToken)"/>
    public async Task<Result<ReservaDto, DomainError>> GetReservaByIdForMeAsync(
        long clienteId,
        long id,
        CancellationToken ct = default)
    {
        _logger.LogDebug(
            "[SERVICE-GET] Buscando reserva con ID {Id}.",
            id);
        var cliente = await _clienteRepository.FindByUserId(clienteId, ct);
        if(cliente is null) 
            return Result.Failure<ReservaDto, DomainError>(NotFoundError.FromResource("Cliente", clienteId.ToString()));
        var response = await _repository.GetByIdForMeAsync(cliente.Id, id, ct);

        if (response is null)
        {
            return Result.Failure<ReservaDto, DomainError>(
                    ReservaErrors.NotFound(id))
                .Tap(_ => _logger.LogWarning(
                    "[SERVICE-GET] No se encontró la reserva con ID {Id}.",
                    id));
        }

        return Result.Success<ReservaDto, DomainError>(response.ToDto())
            .Tap(r => _logger.LogInformation(
                "[SERVICE-GET] Reserva {Codigo} recuperada correctamente.",
                r.CodigoRefencia));
    }

    /// <inheritdoc cref="IReservaService.GetReservaByCodigoReferenciaAsync(string, CancellationToken)"/>
    public async Task<Result<ReservaDto, DomainError>> GetReservaByCodigoReferenciaAsync(
        string codigo,
        CancellationToken ct = default)
    {
        _logger.LogDebug(
            "[SERVICE-GET] Buscando reserva con código {Codigo}.",
            codigo);

        var response = await _repository.GetReservaByCodigoReferenciaAsync(
            codigo,
            ct);

        if (response is null)
        {
            return Result.Failure<ReservaDto, DomainError>(
                    ReservaErrors.NotFound(codigo))
                .Tap(_ => _logger.LogWarning(
                    "[SERVICE-GET] No se encontró la reserva con código {Codigo}.",
                    codigo));
        }

        return Result.Success<ReservaDto, DomainError>(response.ToDto())
            .Tap(r => _logger.LogInformation(
                "[SERVICE-GET] Reserva {Codigo} recuperada correctamente.",
                r.CodigoRefencia));
    }
    /// <inheritdoc cref="IReservaService.GetReservaByCodigoReferenciaAsync(string, CancellationToken)"/>
    public async Task<Result<ReservaDto, DomainError>> GetReservaByCodigoReferenciaForMeAsync(
        long clienteId,
        string codigo,
        CancellationToken ct = default)
    {
        _logger.LogDebug(
            "[SERVICE-GET] Buscando reserva con código {Codigo}.",
            codigo);
        var cliente = await _clienteRepository.FindByUserId(clienteId, ct);
        if(cliente is null) 
            return Result.Failure<ReservaDto, DomainError>(NotFoundError.FromResource("Cliente", clienteId.ToString()));
        var response = await _repository.GetReservaByCodigoReferenciaForMeAsync(cliente.Id, codigo, ct);

        if (response is null)
        {
            return Result.Failure<ReservaDto, DomainError>(
                    ReservaErrors.NotFound(codigo))
                .Tap(_ => _logger.LogWarning(
                    "[SERVICE-GET] No se encontró la reserva con código {Codigo}.",
                    codigo));
        }
        return Result.Success<ReservaDto, DomainError>(response.ToDto())
            .Tap(r => _logger.LogInformation(
                "[SERVICE-GET] Reserva {Codigo} recuperada correctamente.",
                r.CodigoRefencia));
    }

    /// <inheritdoc cref="IReservaService.GetAllReservasAsync(CancellationToken)"/>
    public async Task<Result<List<ReservaDto>, DomainError>> GetAllReservasAsync(
        CancellationToken ct = default)
    {
        _logger.LogDebug(
            "[SERVICE-GETALL] Recuperando todas las reservas.");

        var response = await _repository.GetAllAsync(ct);

        var reservas = response.Select(r => r.ToDto()).ToList();

        return Result.Success<List<ReservaDto>, DomainError>(reservas)
            .Tap(_ => _logger.LogInformation(
                "[SERVICE-GETALL] Se recuperaron {Count} reservas.",
                reservas.Count));
    }
    
    public async Task<Result<byte[], DomainError>> GetFacturaByCodigo(
        long userId,
        string codigo,
        CancellationToken ct = default)
    {
        _logger.LogDebug("[SERVICE-GETALL] Recuperando factura de la reserva.");
        var cliente = await _clienteRepository.FindByUserId(userId, ct);
        if(cliente is null)
            return Result.Failure<byte[], DomainError>(ClienteErrors.NotFound(userId));
        var reserva = await _repository.GetReservaByCodigoReferenciaAsync(codigo, ct);
        if(reserva is null)
            return Result.Failure<byte[], DomainError>(ReservaErrors.NotFound(codigo));
        if(reserva.ClienteId != cliente.Id)
            return Result.Failure<byte[], DomainError>(ForbiddenError.ResourceAccessDenied("La reserva solicitada no le pertenece"));

        var archivo = await _storageService.ReadBytesAsync($"{reserva.CodigoRefencia}.pdf", "facturas");
        if(archivo.IsFailure)
            return Result.Failure<byte[], DomainError>(archivo.Error);
        return Result.Success<byte[], DomainError>(archivo.Value)
            .Tap(_ => _logger.LogInformation(
                "[SERVICE-GETALL] Se recuperaron factura de la reserva."));
    }
    

    // =========================================================
    // PAGINATION
    // =========================================================

    /// <inheritdoc cref="IReservaService.GetPaginatedReservasAsync(int, int, CancellationToken)"/>
    public async Task<Result<PaginatedResouce<ReservaDto>, DomainError>> GetPaginatedReservasAsync(
        int pageNumber,
        int pageSize,
        CancellationToken ct = default)
    {
        _logger.LogDebug(
            "[SERVICE-GETPAGINATED] Recuperando reservas. Página {PageNumber}, tamaño {PageSize}.",
            pageNumber,
            pageSize);

        var response = await _repository.GetPaginatedReservasAsync(
            pageNumber,
            pageSize,
            ct);

        var toResponse = new PaginatedResouce<ReservaDto>(
            response.items.Select(r => r.ToDto()).ToList(),
            response.count,
            response.totalPages,
            response.HasPreviousPage,
            response.HasNextPage);

        return Result.Success<PaginatedResouce<ReservaDto>, DomainError>(
                toResponse)
            .Tap(r => _logger.LogInformation(
                "[SERVICE-GETPAGINATED] Se recuperaron {Count} reservas de la página {PageNumber}.",
                r.Count,
                pageNumber));
    }
    public async Task<Result<PaginatedResouce<ReservaDto>, DomainError>> GetPaginatedReservasByUserIdAsync(
        long id,
        int pageNumber,
        int pageSize,
        CancellationToken ct = default)
    {
        var cliente = await _clienteRepository.FindByUserId(id, ct);

        if (cliente is null)
            return Result.Failure<PaginatedResouce<ReservaDto>, DomainError>(
                NotFoundError.FromResource("Cliente", id.ToString()));

        return await GetPaginatedReservasByCustomerIdAsync(cliente.Id, pageNumber, pageSize, ct);
    }
    
    /// <inheritdoc cref="IReservaService.GetPaginatedReservasByCustomerIdAsync(long, int, int, CancellationToken)"/>
    public async Task<Result<PaginatedResouce<ReservaDto>, DomainError>> GetPaginatedReservasByCustomerIdAsync(
        long id,
        int pageNumber,
        int pageSize,
        CancellationToken ct = default)
    {
        _logger.LogDebug(
            "[SERVICE-GETPAGINATED] Recuperando reservas del cliente {Id}.",
            id);

        var response = await _repository.GetPaginatedReservasByCustomerIdAsync(
            id,
            pageNumber,
            pageSize,
            ct);

        var toResponse = new PaginatedResouce<ReservaDto>(
            response.items.Select(r => r.ToDto()).ToList(),
            response.count,
            response.totalPages,
            response.HasPreviousPage,
            response.HasNextPage);

        return Result.Success<PaginatedResouce<ReservaDto>, DomainError>(
                toResponse)
            .Tap(r => _logger.LogInformation(
                "[SERVICE-GETPAGINATED] Se recuperaron {Count} reservas del cliente {Id}.",
                r.Count,
                id));
    }

    /// <inheritdoc cref="IReservaService.GetPaginatedReservasByEmployeeIdAsync(long, int, int, CancellationToken)"/>
    public async Task<Result<PaginatedResouce<ReservaDto>, DomainError>> GetPaginatedReservasByEmployeeIdAsync(
        long id,
        int pageNumber,
        int pageSize,
        CancellationToken ct = default)
    {
        _logger.LogDebug(
            "[SERVICE-GETPAGINATED] Recuperando reservas del trabajador {Id}.",
            id);

        var response = await _repository.GetPaginatedReservasByEmployeeIdAsync(
            id,
            pageNumber,
            pageSize,
            ct);

        var toResponse = new PaginatedResouce<ReservaDto>(
            response.items.Select(r => r.ToDto()).ToList(),
            response.count,
            response.totalPages,
            response.HasPreviousPage,
            response.HasNextPage);

        return Result.Success<PaginatedResouce<ReservaDto>, DomainError>(
                toResponse)
            .Tap(r => _logger.LogInformation(
                "[SERVICE-GETPAGINATED] Se recuperaron {Count} reservas del trabajador {Id}.",
                r.Count,
                id));
    }

    // =========================================================
    // UPDATE
    // =========================================================

    /// <inheritdoc cref="IReservaService.UpdateNotaAsync(string, ReservaUpdateNotaRequestDto, CancellationToken)"/>
    public async Task<Result<ReservaDto, DomainError>> UpdateNotaAsync(
        string codigoReferencia,
        ReservaUpdateNotaRequestDto request,
        CancellationToken ct = default)
    {
        _logger.LogDebug(
            "[SERVICE-UPDATE] Actualizando notas de la reserva {Codigo}.",
            codigoReferencia);

        var response = await _repository.UpdateNotaAsync(
            codigoReferencia,
            request,
            ct);

        if (response is null)
        {
            return Result.Failure<ReservaDto, DomainError>(
                    ReservaErrors.NotFound(codigoReferencia))
                .Tap(_ => _logger.LogWarning(
                    "[SERVICE-UPDATE] No se encontró la reserva {Codigo}.",
                    codigoReferencia));
        }

        return Result.Success<ReservaDto, DomainError>(response.ToDto())
            .Tap(r => _logger.LogInformation(
                "[SERVICE-UPDATE] Notas de la reserva {Codigo} actualizadas correctamente.",
                r.CodigoRefencia));
    }

    /// <inheritdoc cref="IReservaService.UpdateFechasAsync(string, ReservaUpdateFechaRequestDto, CancellationToken)"/>
    public async Task<Result<ReservaDto, DomainError>> UpdateFechasAsync(string codigoReferencia, ReservaUpdateFechaRequestDto request, CancellationToken ct = default)
    {
        // ====================================
        // 1. Conversión de fechas a UTC
        // ====================================
        _logger.LogDebug("[SERVICE-UPDATE] Actualizando fechas de la reserva {Codigo}.", codigoReferencia);
        // Convertimos las fechas recibidas en horario de Madrid a UTC
        // para mantener la coherencia temporal en el almacenamiento.
        var fechaRecogidaUtc = request.FechaRecogida.ConvertirMadridAUtc();
        var fechaDevolucionUtc = request.FechaDevolucion.ConvertirMadridAUtc();
        // ====================================
        // 2. Se obtiene la reserva y se verifica el estado actual,
        //    así no se modifican reservas ya confirmadas
        // ====================================
        var responseReserva = await GetReservaAndCheckState(codigoReferencia, ct);
        if(responseReserva.IsFailure) return responseReserva.Error;
        var reserva = responseReserva.Value;
        // ====================================
        // 2. Obtención del cliente y la oficina
        // ====================================
        var cliente = await _clienteRepository.FindByUserId(
            reserva.ClienteId, ct);
        if (cliente is null)
            return Result.Failure<ReservaDto, DomainError>(
                NotFoundError.FromResource(
                    "Cliente", reserva.ClienteId.ToString()));
        // Obtenemos la oficina para comprobar sus horarios de atención.
        // TODO: Obtener la oficina correspondiente en lugar de utilizar el ID 1.
        var oficina = await _repository.GetOficinaById(1, ct);
        if (oficina is null)
            return Result.Failure<ReservaDto, DomainError>(
                NotFoundError.FromResource("Oficina", "1"));
        // ====================================
        // 3. Validación de fechas y requisitos del cliente
        // ====================================
        // RF-13: la edad del cliente se comprueba en la fecha de recogida,
        // no en la fecha en la que realiza la reserva.
        var fechaResponse = await CheckDates(fechaRecogidaUtc, fechaDevolucionUtc, cliente, oficina);
        if (fechaResponse.IsFailure) return Result.Failure<ReservaDto, DomainError>(fechaResponse.Error);
        Reserva reservaActualizada;
        Models.Vehiculo vehiculo;
        try
        {
            await _unitOfWork.BeginTransactionAsync(ct);

            // ====================================
            // 4. Disponibilidad del vehículo
            // ====================================
            await _vehiculoRepository.BloquearVehiculoAsync(reserva.VehiculoId!, ct);
            // Comprobamos que el vehículo esté disponible para las nuevas fechas
            var disponibilidad = await _disponibilidadService.EstaDisponibleAsync(
                reserva.VehiculoId!,
                fechaRecogidaUtc,
                fechaDevolucionUtc,
                reserva.Id,
                ct);
            if (disponibilidad.IsFailure)
            {
                await _unitOfWork.RollbackTransactionAsync(ct);
                return Result.Failure<ReservaDto, DomainError>(disponibilidad.Error);
            }
            // ====================================
            // 5. Recalcular el total de la reserva con las nuevas fechas
            // ====================================
            var recalculateResponse = await RecalculateReservation(codigoReferencia, reserva, request, ct);
            if(recalculateResponse.IsFailure) {
                await _unitOfWork.RollbackTransactionAsync(ct);
                return Result.Failure<ReservaDto, DomainError>(recalculateResponse.Error);
            }
            // ====================================
            // 6. Generar pago dependiendo del estado de la reserva.
            // ====================================
            var pagoResponse = await CrearPagoAsync(recalculateResponse.Value.estadoAnterior, recalculateResponse.Value.diferencia, reserva.Id, reserva.PrecioTotal, recalculateResponse.Value.precioAnterior, ct);
            if(pagoResponse.IsFailure) {
                await _unitOfWork.RollbackTransactionAsync(ct);
                return Result.Failure<ReservaDto, DomainError>(pagoResponse.Error);
            }
            reservaActualizada = recalculateResponse.Value.reserva;
            vehiculo = disponibilidad.Value;
            // Guardamos los cambios y confirmamos la transacción
            await _unitOfWork.SaveChangesAsync();
            await _unitOfWork.CommitTransactionAsync();
        }
        catch (Exception ex)
        {
            // Si ocurre un error, deshacemos los cambios
            _logger.LogError(ex, "[SERVICE-UPDATE] Error al actualizar las fechas de la reserva {Codigo}.", codigoReferencia);
            await _unitOfWork.RollbackTransactionAsync(ct);
            throw;
        }
        // ====================================
        // 7. Generación y almacenamiento de la factura
        // ====================================
        // La reserva ya está confirmada en la base de datos.
        // Generamos su factura en formato PDF y la almacenamos.
        var factura = _facturaService.GenerarFacturaPdf(reservaActualizada);
        await _storageService.SaveBytesAsync(factura, $"{reservaActualizada.CodigoRefencia}.pdf", "facturas");
        // ====================================
        // 8. Ejecución de eventos y notificaciones
        // ====================================
        await NotificarByEmailCambioEstadoAsync(reservaActualizada, reservaActualizada.Estado, ct, Attachment: factura, AttachmentFileName: $"{reservaActualizada.CodigoRefencia}.pdf");
        await SignalREvents(reservaActualizada, cliente, "Reserva Actualizada", "Se ha modificado la fecha de su reserva.",
            new
            {
                reservaActualizada.FechaRecogida,
                reservaActualizada.FechaDevolucion,
                vehiculo.Matricula,
                reservaActualizada.Estado
            });
            return Result.Success<ReservaDto, DomainError>(reservaActualizada.ToDto())
                .Tap(r => _logger.LogInformation("[SERVICE-UPDATE] Fechas de la reserva {Codigo} actualizadas correctamente.", r.CodigoRefencia));
    }
    private async Task<Result<(decimal precioAnterior, Estado estadoAnterior, Reserva reserva, decimal diferencia), DomainError>> RecalculateReservation(string codigoReferencia , Reserva reserva, ReservaUpdateFechaRequestDto request, CancellationToken ct)
    {
        // Actualizamos las fechas de la reserva
        // Guardamos el importe total anterior y el estado. por si llegara a cambiar de pendiente a confirmada
        var precioAnterior = reserva.PrecioTotal;
        var estadoAnterior = reserva.Estado;
        var response = await _repository.UpdateFechasAsync(codigoReferencia, request, ct);
        if (response is null)
            return Result.Failure<(decimal precioAnterior, Estado estadoAnterior, Reserva reserva, decimal diferencia), DomainError>(ReservaErrors.NotFound(codigoReferencia));
        // recalculamos las lineas que son diarias ya que tienen un precio diferente por el cambio de cantidad de días
        var nuevosDias = response.CalcularDiasAlquiler();
        response.Lineas.Where(l => l.TipoPrecio == TipoPrecio.Diario).ToList().ForEach(l =>
        {
            l.Cantidad = nuevosDias; // se le asignan los nuevos días solo a los que son diarios
            l.CalcularSubtotal();   // ya que a los otros se l
        });
        var total =  _lineaService.CalculateTotalByLineas(response.Lineas);
        response.PrecioTotal = total;
        // Calculamos la diferencia para saber si restamos o sumamos
        var diferencia = response.PrecioTotal - precioAnterior;
        return Result.Success<(decimal precioAnterior, Estado estadoAnterior, Reserva reserva, decimal diferencia), DomainError>((precioAnterior, estadoAnterior, response, diferencia));
    }
    private async Task<Result<Reserva, DomainError>> GetReservaAndCheckState(
        string codigo,
        CancellationToken ct
    )
    {
        // Comprobamos si existe la reserva
        var reserva = await _repository.GetReservaByCodigoReferenciaAsync(codigo, ct);
        if (reserva is null) return Result.Failure<Reserva, DomainError>(ReservaErrors.NotFound(codigo));
        if (reserva.Estado != Estado.Confirmada && reserva.Estado != Estado.Pendiente)
            return Result.Failure<Reserva, DomainError>(
                ReservaErrors.TransicionEstadoNoValida(reserva.Estado, reserva.Estado));
        return Result.Success<Reserva, DomainError>(reserva);
    }
    
    private async Task<Result<PagoResponseDto?, DomainError>> CrearPagoAsync(
        Estado estadoAnterior,
        decimal diferencia,
        long reservaId,
        decimal precioTotal,
        decimal precioAnterior,
        CancellationToken ct = default)
    {
        if (estadoAnterior == Estado.Pendiente)
        {
            var pagoResponse = await _pagoService.CrearPagoAsync(
                reservaId,
                precioTotal,
                TipoOperacionPago.PagoInicial,
                ct);

            if (pagoResponse.IsFailure)
                return Result.Failure<PagoResponseDto?, DomainError>(pagoResponse.Error);
        }
        else if (estadoAnterior == Estado.Confirmada && diferencia != 0)
        {
            var tipoOperacion = diferencia > 0
                ? TipoOperacionPago.PagoAdicional
                : TipoOperacionPago.DevolucionParcial;

            var pagoResponse = await _pagoService.CrearPagoAsync(
                reservaId,
                Math.Abs(diferencia),
                tipoOperacion,
                ct);

            if (pagoResponse.IsFailure)
                return Result.Failure<PagoResponseDto?, DomainError>(pagoResponse.Error);
        }

        return Result.Success<PagoResponseDto?, DomainError>(null);
    }


    /// <inheritdoc cref="IReservaService.UpdateStatusAsync(string, ReservaUpdateStatusRequestDto, CancellationToken)"/>
    public async Task<Result<ReservaDto, DomainError>> UpdateStatusAsync(
        string codigoReferencia,
        ReservaUpdateStatusRequestDto request,
        CancellationToken ct = default)
    {
        _logger.LogDebug("[SERVICE-UPDATE] Actualizando estado de la reserva {Codigo}.", codigoReferencia);
        var reserva = await _repository.GetReservaByCodigoReferenciaAsync(codigoReferencia, ct);
        if(reserva is null)
            return Result.Failure<ReservaDto, DomainError>(
                ReservaErrors.NotFound(codigoReferencia));

        return await UpdateStatusAsync(reserva, request, ct);
    }
    /// <inheritdoc cref="IReservaService.UpdateStatusAsync(long, ReservaUpdateStatusRequestDto, CancellationToken, bool)"/>
    public async Task<Result<ReservaDto, DomainError>> UpdateStatusAsync(
        long id,
        ReservaUpdateStatusRequestDto request,
        CancellationToken ct = default, bool esInterno = false) // el esInterno permite verificar si es una petición interna, por lo que
        //asigno un rowversion a la request ya que es el mismo sistema el que está haciendo la modificación
    {
        _logger.LogDebug("[SERVICE-UPDATE] Actualizando estado de la reserva {id}.", id);
        var reserva = await _repository.GetByIdAsync(id, ct); 
        if(reserva is null)
            return Result.Failure<ReservaDto, DomainError>(
                ReservaErrors.NotFound(id));
        if(esInterno) request = request with{ RowVersion = reserva.RowVersion  };
        return await UpdateStatusAsync(reserva, request, ct);
    }
    private async Task<Result<ReservaDto, DomainError>> UpdateStatusAsync(
        Reserva reserva,
        ReservaUpdateStatusRequestDto request,
        CancellationToken ct = default)
    {
        // Comprobar ssi se puede transicionar entre un estado y otro
        if (!reserva.Estado.PuedeTransicionarA(request.Estado))
        {
            return Result.Failure<ReservaDto, DomainError>(
                ReservaErrors.TransicionEstadoNoValida(
                    reserva.Estado,
                    request.Estado));
        }

        EstadoEnum? nuevoEstadoVehiculo = request.Estado switch
        {
            Estado.Confirmada => EstadoEnum.Reservado,
            Estado.EnCurso => EstadoEnum.EnAlquiler,
            Estado.Finalizada => EstadoEnum.Disponible,
            Estado.Cancelada => EstadoEnum.Disponible,
            _ => null
        };

        await _unitOfWork.BeginTransactionAsync(ct);

        try
        {
            // Bloquear el vehículo mientras se actualiza el estado.
            await _vehiculoRepository.BloquearVehiculoAsync(
                reserva.VehiculoId!,
                ct);

            var response = await _repository.UpdateStatusAsync(
                reserva.CodigoRefencia!,
                request,
                ct);

            if (response is null)
            {
                await _unitOfWork.RollbackTransactionAsync(ct);

                return Result.Failure<ReservaDto, DomainError>(
                    ReservaErrors.NotFound(reserva.CodigoRefencia!));
            }

            if (nuevoEstadoVehiculo.HasValue)
            {
                if (nuevoEstadoVehiculo == EstadoEnum.Disponible)
                {
                    var existenReservasActivas =
                        await _repository.ExistsReservasActivasAsync(
                            reserva.VehiculoId!,
                            reserva.Id,
                            ct);

                    if (existenReservasActivas)
                    {
                        nuevoEstadoVehiculo = EstadoEnum.Reservado;
                    }
                }

                await _vehiculoRepository.UpdateEstado(
                    reserva.VehiculoId!,
                    nuevoEstadoVehiculo.Value,
                    ct);
            }

            await _unitOfWork.SaveChangesAsync();
            await _unitOfWork.CommitTransactionAsync();
            
            // Notificar al cliente por correo electrónico sobre el cambio de estado
            await NotificarByEmailCambioEstadoAsync(reserva, request.Estado, ct);
            // TODO: 

            return Result.Success<ReservaDto, DomainError>(response.ToDto())
                .Tap(r => _logger.LogInformation(
                    "[SERVICE-UPDATE] Estado de la reserva {Codigo} actualizado correctamente.",
                    r.CodigoRefencia));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[SERVICE-UPDATE] Error al actualizar el estado de la reserva {Codigo}.", reserva.CodigoRefencia);

            await _unitOfWork.RollbackTransactionAsync(ct);
            throw;
        }
    }
    
    /// <inheritdoc cref="IReservaService.ConfirmarRecogidaAsync(string, CancellationToken)"/>
    public async Task<Result<ReservaDto, DomainError>> ConfirmarRecogidaAsync(string codigoReferencia, CancellationToken ct = default)
    {
        _logger.LogDebug(
            "[SERVICE-CONFIRMAR-RECOGIDA] Confirmando recogida de la reserva {Codigo}.",
            codigoReferencia);

        var reserva = await _repository.GetReservaByCodigoReferenciaAsync(
            codigoReferencia,
            ct);

        if (reserva is null)
            return Result.Failure<ReservaDto, DomainError>(
                ReservaErrors.NotFound(codigoReferencia));

        // Comprobar si se puede realizar la transición a EnCurso.
        if (!reserva.Estado.PuedeTransicionarA(Estado.EnCurso))
            return Result.Failure<ReservaDto, DomainError>(
                ReservaErrors.TransicionEstadoNoValida(
                    reserva.Estado,
                    Estado.EnCurso));

        await _unitOfWork.BeginTransactionAsync(ct);

        try
        {
            // Bloquear el vehículo mientras se actualiza la reserva.
            await _vehiculoRepository.BloquearVehiculoAsync(
                reserva.VehiculoId!,
                ct);

            var response = await _repository.UpdateStatusAsync(
                codigoReferencia,
                new ReservaUpdateStatusRequestDto(
                    Estado.EnCurso,
                    reserva.RowVersion),
                ct);

            if (response is null)
            {
                await _unitOfWork.RollbackTransactionAsync(ct);

                return Result.Failure<ReservaDto, DomainError>(
                    ReservaErrors.NotFound(codigoReferencia));
            }

            // Actualizar el estado del vehículo a EnAlquiler.
            await _vehiculoRepository.UpdateEstado(
                reserva.VehiculoId!,
                EstadoEnum.EnAlquiler,
                ct);

            await _unitOfWork.SaveChangesAsync();
            await _unitOfWork.CommitTransactionAsync();

            // Notificar al cliente por correo electrónico sobre el cambio de estado
            await NotificarByEmailCambioEstadoAsync(reserva, Estado.EnCurso, ct);
           // Registrar evento de recogida en Cassandra.
            var evento = new ReservaEvento
            {
                EventoId = Guid.NewGuid(),
                ReservaId = reserva.Id,
                CodigoReferencia = reserva.CodigoRefencia ?? string.Empty,
                TipoEvento = "VehiculoRecogido",
                FechaEvento = DateTime.UtcNow,
                VehiculoId = reserva.VehiculoId!,
                Modelo = reserva.Vehiculo?.Modelo ?? string.Empty,
                Categoria = reserva.Vehiculo?.categoria.ToString() ?? string.Empty,
                Polizas = reserva.Lineas
                    .Where(l => l.Tipo == TipoLinea.Poliza)
                    .Select(l => l.Concepto)
                    .ToList(),
                FechaRecogida = reserva.FechaRecogida,
                FechaDevolucion = reserva.FechaDevolucion
            };

            await _reservaEventoService.RegistrarEventoAsync(evento);

            return Result.Success<ReservaDto, DomainError>(response.ToDto())
                .Tap(r => _logger.LogInformation(
                    "[SERVICE-CONFIRMAR-RECOGIDA] Recogida confirmada correctamente para la reserva {Codigo}.",
                    r.CodigoRefencia));
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "[SERVICE-CONFIRMAR-RECOGIDA] Error al confirmar la recogida de la reserva {Codigo}.",
                codigoReferencia);

            await _unitOfWork.RollbackTransactionAsync(ct);
            throw;
        }
    }   

    
    /// <inheritdoc cref="IReservaService.ConfirmarDevolucionAsync(string, CancellationToken)"/>
    public async Task<Result<ReservaDto, DomainError>> ConfirmarDevolucionAsync(
        string codigoReferencia,
        CancellationToken ct = default)
    {
        _logger.LogDebug(
            "[SERVICE-CONFIRMAR-DEVOLUCION] Confirmando devolución de la reserva {Codigo}.",
            codigoReferencia);

        // ====================================
        // 1. Obtener la reserva
        // ====================================
        var reserva = await _repository.GetReservaByCodigoReferenciaAsync(
            codigoReferencia,
            ct);

        if (reserva is null)
            return Result.Failure<ReservaDto, DomainError>(
                ReservaErrors.NotFound(codigoReferencia));

        // ====================================
        // 2. Comprobar la transición de estado
        // ====================================
        // Solo se permite finalizar la reserva si su estado
        // admite la transición a Finalizada.
        if (!reserva.Estado.PuedeTransicionarA(Estado.Finalizada))
            return Result.Failure<ReservaDto, DomainError>(
                ReservaErrors.TransicionEstadoNoValida(
                    reserva.Estado,
                    Estado.Finalizada));
        Reserva? response;
        try
        {
            // ====================================
            // 3. Iniciar transacción y bloquear el vehículo
            // ====================================
            await _unitOfWork.BeginTransactionAsync(ct);

            // Bloqueamos el vehículo para evitar modificaciones
            // concurrentes mientras se confirma la devolución.
            await _vehiculoRepository.BloquearVehiculoAsync(
                reserva.VehiculoId!,
                ct);

            // ====================================
            // 4. Actualizar el estado de la reserva
            // ====================================
            response = await _repository.UpdateStatusAsync(
                codigoReferencia,
                new ReservaUpdateStatusRequestDto(
                    Estado.Finalizada,
                    reserva.RowVersion),
                ct);

            if (response is null)
            {
                await _unitOfWork.RollbackTransactionAsync(ct);

                return Result.Failure<ReservaDto, DomainError>(
                    ReservaErrors.NotFound(codigoReferencia));
            }

            // ====================================
            // 5. Comprobar las reservas activas del vehículo
            // ====================================
            var existenReservasActivas = await _repository.ExistsReservasActivasAsync(
                reserva.VehiculoId!,
                reserva.Id,
                ct);

            // ====================================
            // 6. Actualizar el estado del vehículo
            // ====================================
            // Si existen otras reservas activas, el vehículo
            // permanece reservado. En caso contrario, queda disponible.
            var nuevoEstadoVehiculo = existenReservasActivas
                ? EstadoEnum.Reservado
                : EstadoEnum.Disponible;

            await _vehiculoRepository.UpdateEstado(reserva.VehiculoId!, nuevoEstadoVehiculo, ct);
            // ====================================
            // 7. Guardar los cambios y confirmar
            // ====================================
            await _unitOfWork.SaveChangesAsync(ct);
            await _unitOfWork.CommitTransactionAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[SERVICE-CONFIRMAR-DEVOLUCION] Error al confirmar la devolución de la reserva {Codigo}.", codigoReferencia);
            await _unitOfWork.RollbackTransactionAsync(ct);
            throw;
        }

        // ====================================
        // 8. Notificar al cliente por correo
        // ====================================
        await NotificarByEmailCambioEstadoAsync(reserva, Estado.Finalizada, ct);

        // ====================================
        // 9. Registrar el evento de devolución en Cassandra
        // ====================================
        var evento = new ReservaEvento
        {
            EventoId = Guid.NewGuid(),
            ReservaId = reserva.Id,
            CodigoReferencia = reserva.CodigoRefencia ?? string.Empty,
            TipoEvento = "VehiculoDevuelto",
            FechaEvento = DateTime.UtcNow,
            VehiculoId = reserva.VehiculoId!,
            Modelo = reserva.Vehiculo?.Modelo ?? string.Empty,
            Categoria = reserva.Vehiculo?.categoria.ToString() ?? string.Empty,
            Polizas = reserva.Lineas
                .Where(l => l.Tipo == TipoLinea.Poliza)
                .Select(l => l.Concepto)
                .ToList(),
            FechaRecogida = reserva.FechaRecogida,
            FechaDevolucion = reserva.FechaDevolucion
        };

        await _reservaEventoService.RegistrarEventoAsync(evento);

        // ====================================
        // 10. Devolver el resultado
        // ====================================
        var dto = response.ToDto();

        _logger.LogInformation(
            "[SERVICE-CONFIRMAR-DEVOLUCION] Devolución confirmada correctamente para la reserva {Codigo}.",
            dto.CodigoRefencia);

        return Result.Success<ReservaDto, DomainError>(dto);
    }

    /// <inheritdoc cref="IReservaService.CancelarReservaAsync(string, CancellationToken)"/>
    public async Task<Result<ReservaDto, DomainError>> CancelarReservaAsync(
        string codigoReferencia,
        CancellationToken ct = default)
    {
        _logger.LogDebug(
            "[SERVICE-CANCELAR-RESERVA] Cancelando reserva {Codigo}.",
            codigoReferencia);

        // ====================================
        // 1. Obtener la reserva
        // ====================================
        var reserva = await _repository.GetReservaByCodigoReferenciaAsync(codigoReferencia, ct);

        if (reserva is null)
            return Result.Failure<ReservaDto, DomainError>(
                ReservaErrors.NotFound(codigoReferencia));

        // ====================================
        // 2. Validar la transición de estado
        // ====================================
        if (!reserva.Estado.PuedeTransicionarA(Estado.Cancelada))
            return Result.Failure<ReservaDto, DomainError>(
                ReservaErrors.TransicionEstadoNoValida(reserva.Estado, Estado.Cancelada));

        // ====================================
        // 3. Obtener los datos del cliente
        // ====================================
        var cliente = await _clienteRepository.FindByUserId(reserva.ClienteId, ct);

        if (cliente is null)
            return Result.Failure<ReservaDto, DomainError>(
                NotFoundError.FromResource("Cliente", reserva.ClienteId.ToString()));
        Reserva response;
        try
        {
            // ====================================
            // 4. Iniciar la transacción y bloquear el vehículo
            // ====================================
            await _unitOfWork.BeginTransactionAsync(ct);

            await _vehiculoRepository.BloquearVehiculoAsync(
                reserva.VehiculoId!,
                ct);

            // ====================================
            // 5. Actualizar el estado de la reserva
            // ====================================
            var reservaActualizada = await _repository.UpdateStatusAsync(
                codigoReferencia,
                new ReservaUpdateStatusRequestDto(
                    Estado.Cancelada,
                    reserva.RowVersion),
                ct);

            if (reservaActualizada is null)
            {
                await _unitOfWork.RollbackTransactionAsync(ct);

                return Result.Failure<ReservaDto, DomainError>(
                    ReservaErrors.NotFound(codigoReferencia));
            }
            response = reservaActualizada;
            // ====================================
            // 6. Actualizar el estado del vehículo
            // ====================================
            var existenReservasActivas = await _repository.ExistsReservasActivasAsync(reserva.VehiculoId!, reserva.Id, ct);

            var nuevoEstadoVehiculo = existenReservasActivas
                ? EstadoEnum.Reservado
                : EstadoEnum.Disponible;

            if (reserva.Vehiculo!.Estado.PuedeTransicionarA(nuevoEstadoVehiculo))
            {
                await _vehiculoRepository.UpdateEstado(
                    reserva.VehiculoId!,
                    nuevoEstadoVehiculo,
                    ct);
            }

            // ====================================
            // 7. Realizar la devolución del importe
            // ====================================
            var pagoResponse = await _pagoService.CrearPagoAsync(
                reserva.Id,
                reserva.PrecioTotal,
                TipoOperacionPago.DevolucionTotal);

            if (pagoResponse.IsFailure)
            {
                await _unitOfWork.RollbackTransactionAsync(ct);

                return Result.Failure<ReservaDto, DomainError>(
                    pagoResponse.Error);
            }
            // ====================================
            // 8. Guardar los cambios y confirmar
            // ====================================
            await _unitOfWork.SaveChangesAsync(ct);
            await _unitOfWork.CommitTransactionAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[SERVICE-CANCELAR-RESERVA] Error al cancelar la reserva {Codigo}.", codigoReferencia);
            await _unitOfWork.RollbackTransactionAsync(ct);
            throw;
        }

        // ====================================
        // 9. Registrar eventos y notificación
        // ====================================
        await CassandraEvents(reserva, reserva.Vehiculo!, "ReservaCancelada");
        await SignalREvents(reserva, cliente, "Reserva cancelada", "Tu reserva ha sido cancelada correctamente.", 
            new {
                    reserva.CodigoRefencia,
                    reserva.FechaRecogida,
                    reserva.FechaDevolucion,
                    response.Estado
                });
        // ====================================
        // 10. Devolver el resultado
        // ====================================
        var dto = response.ToDto();
        _logger.LogInformation("[SERVICE-CANCELAR-RESERVA] Reserva {Codigo} cancelada correctamente.", dto.CodigoRefencia);
        return Result.Success<ReservaDto, DomainError>(dto);
    }
   
    /// <inheritdoc cref="IReservaService.UpdateVehicleAsync(string, ReservaUpdateVehicleRequestDto, CancellationToken)"/>
    public async Task<Result<ReservaDto, DomainError>> UpdateVehicleAsync(
        string codigoReferencia,
        ReservaUpdateVehicleRequestDto request,
        CancellationToken ct = default)
    {
        _logger.LogDebug(
            "[SERVICE-UPDATE] Actualizando vehículo de la reserva {Codigo}.",
            codigoReferencia);

        // ====================================
        // 1. Obtener la reserva
        // ====================================
        var reserva = await _repository.GetReservaByCodigoReferenciaAsync(codigoReferencia, ct);
        if (reserva is null)
            return Result.Failure<ReservaDto, DomainError>(
                ReservaErrors.NotFound(codigoReferencia));

        // ====================================
        // 2. Comprobar el estado de la reserva
        // ====================================
        // RF-41: Solo se permite modificar el vehículo
        // de reservas Pendientes o Confirmadas.
        if (reserva.Estado != Estado.Confirmada &&
            reserva.Estado != Estado.Pendiente)
        {
            return Result.Failure<ReservaDto, DomainError>(
                ReservaErrors.TransicionEstadoNoValida(reserva.Estado, reserva.Estado));
        }

        // ====================================
        // 3. Obtener los datos del cliente
        // ====================================
        var cliente = await _clienteRepository.FindByIdAsync(reserva.ClienteId, ct);
        if (cliente is null)
            return Result.Failure<ReservaDto, DomainError>(
                NotFoundError.FromResource("Cliente", reserva.ClienteId.ToString()));

        // ====================================
        // 4. Guardar los datos anteriores
        // ====================================
        var estadoAnterior = reserva.Estado;

        try
        {
            // ====================================
            // 5. Iniciar transacción y bloquear el vehículo
            // ====================================
            await _unitOfWork.BeginTransactionAsync(ct);

            await _vehiculoRepository.BloquearVehiculoAsync(
                request.VehiculoId!,
                ct);

            // ====================================
            // 6. Comprobar disponibilidad del nuevo vehículo
            // ====================================
            var disponibilidad = await _disponibilidadService.EstaDisponibleAsync(
                request.VehiculoId!,
                reserva.FechaRecogida,
                reserva.FechaDevolucion,
                reserva.Id,
                ct);

            if (disponibilidad.IsFailure)
            {
                await _unitOfWork.RollbackTransactionAsync(ct);
                return Result.Failure<ReservaDto, DomainError>(disponibilidad.Error);
            }

            // ====================================
            // 7. Recalcular el precio de la reserva
            // ====================================
            var updateResponse = await RecalculateReservationWhenVehicleChange(codigoReferencia, reserva, request, disponibilidad.Value, ct);
            if(updateResponse.IsFailure) {
                await _unitOfWork.RollbackTransactionAsync(ct);    
                return Result.Failure<ReservaDto, DomainError>(updateResponse.Error);
            }
            // ====================================
            // 8. Ajustar el pago de la reserva
            // ====================================
            var pagoResponse = await CrearPagoAsync(estadoAnterior, updateResponse.Value.diferencia, updateResponse.Value.reserva.Id, reserva.PrecioTotal, updateResponse.Value.precioAnterior, ct);
            if (pagoResponse.IsFailure)
            {
                await _unitOfWork.RollbackTransactionAsync(ct);
                return Result.Failure<ReservaDto, DomainError>(pagoResponse.Error);
            }
            // ====================================
            // 9. Guardar los cambios y confirmar
            // ====================================
            await _unitOfWork.SaveChangesAsync(ct);
            await _unitOfWork.CommitTransactionAsync(ct);

            // ====================================
            // 10. Generar y almacenar la factura
            // ====================================
            var factura = _facturaService.GenerarFacturaPdf(reserva);
            await _storageService.SaveBytesAsync(factura, $"{reserva.CodigoRefencia!}.pdf", "facturas");
            // ====================================
            // 11. Notificar el cambio por correo y websocket
            // ====================================
            await NotificarByEmailCambioEstadoAsync(reserva, Estado.Modificada, ct, factura, reserva.CodigoRefencia);
            await SignalREvents(updateResponse.Value.reserva, cliente, "Actualizada", "El vehículo de tu reserva ha sido actualizado correctamente.", new
                    {
                        reserva.FechaRecogida,
                        reserva.FechaDevolucion,
                        disponibilidad.Value.Matricula,
                        reserva.Estado
                    });
            // ====================================
            // 12. Devolver el resultado
            // ====================================
            var dto = updateResponse.Value.reserva.ToDto();
            _logger.LogInformation("[SERVICE-UPDATE] Vehículo de la reserva {Codigo} actualizado correctamente.", codigoReferencia);
            return Result.Success<ReservaDto, DomainError>(dto);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "[SERVICE-UPDATE] Error al actualizar el vehículo de la reserva {Codigo}.",
                codigoReferencia);

            await _unitOfWork.RollbackTransactionAsync(ct);

            throw;
        }
    }

     private async Task<Result<(decimal precioAnterior, Reserva reserva, decimal diferencia), DomainError>> RecalculateReservationWhenVehicleChange(string codigoReferencia , Reserva reserva, ReservaUpdateVehicleRequestDto request, Models.Vehiculo vehiculo, CancellationToken ct)
    {
        var precioAnterior = reserva.PrecioTotal;
        var response = await _repository.UpdateVehicleAsync(codigoReferencia, request, ct);

        if (response is null)
            return Result.Failure<(decimal precioAnterior, Reserva reserva, decimal diferencia), DomainError>(ReservaErrors.NotFound(codigoReferencia));

        foreach (var linea in reserva.Lineas.Where(
                    l => l.Tipo == TipoLinea.Vehiculo))
        {
            linea.PrecioUnitario = vehiculo.precioPorDia;
            linea.CalcularSubtotal();
        }

        reserva.PrecioTotal = _lineaService.CalculateTotalByLineas(
            reserva.Lineas);

        var diferencia = reserva.PrecioTotal - precioAnterior;
        return Result.Success<(decimal, Reserva, decimal), DomainError>((precioAnterior, response, diferencia));
    }

    // =========================================================
    // EXISTS
    // =========================================================

    /// <inheritdoc cref="IReservaService.ExistsAsync(long, CancellationToken)"/>
    public async Task<Result<bool, DomainError>> ExistsAsync(
        long id,
        CancellationToken ct = default)
    {
        _logger.LogDebug("[SERVICE-EXISTS] Comprobando existencia de la reserva {Id}.", id);

        var response = await _repository.ExistsAsync(id, ct);

        return Result.Success<bool, DomainError>(response)
            .Tap(exists => _logger.LogDebug(
                "[SERVICE-EXISTS] La reserva {Id} {Estado}.",
                id,
                exists ? "existe" : "no existe"));
    }

    /// <summary>
    /// Procesa las reservas pendientes que han superado el tiempo de espera
    /// para la recogida y marca como NoPresentado aquellas cuyos clientes
    /// no se han presentado.
    /// Además, gestiona la devolución parcial correspondiente y actualiza
    /// el estado del vehículo según sus reservas activas.
    /// </summary>
    /// <param name="ct">Token de cancelación del proceso.</param>
    public async Task ProcesarReservasPendientesAsync(
        CancellationToken ct = default)
    {
        // ====================================
        // 1. Obtenemos las reservas pendientes
        // ====================================
        _logger.LogInformation("[BACKGROUND-RESERVAS] Iniciando comprobación de reservas pendientes.");

        var ahoraUtc = DateTime.UtcNow;
        // Recuperamos las reservas cuya hora de recogida ya ha superado
        // el margen establecido para considerar que el cliente no se ha presentado.
        var reservas = await _repository.GetReservasNoPresentadasAsync(ahoraUtc, ct);
        if (reservas.Count == 0)
        {
            _logger.LogDebug("[BACKGROUND-RESERVAS] No hay reservas pendientes de procesar.");
            return;
        }
        // ====================================
        // 2. Procesamiento individual de las reservas
        // ====================================
        foreach (var reserva in reservas)
        {
            ct.ThrowIfCancellationRequested();
            Reserva? reservaProcesada = null;
            try
            {
                // ====================================
                // 3. Inicio de la transacción y bloqueo del vehículo
                // ====================================
                await _unitOfWork.BeginTransactionAsync(ct);
                await _vehiculoRepository.BloquearVehiculoAsync(reserva.VehiculoId!, ct);
                // Volvemos a recuperar la reserva dentro de la transacción
                // para trabajar con su estado y datos más recientes además de darle seguimiento
                var reservaActual = await _repository.GetByIdAsync(reserva.Id, ct);

                // Comprobamos que la reserva siga existiendo, que haya
                // transcurrido al menos una hora desde la recogida y que
                // permita realizar la transición al estado NoPresentado.
                if (reservaActual is null ||
                    reservaActual.FechaRecogida.AddHours(1) > DateTime.UtcNow ||
                    !reservaActual.Estado.PuedeTransicionarA(Estado.NoPresentado))
                {
                    await _unitOfWork.RollbackTransactionAsync(ct);
                    continue;
                }
                // ====================================
                // 4. Actualización del estado de la reserva
                // ====================================
                // Marcamos la reserva como NoPresentado al haberse superado
                // el tiempo de espera sin que el cliente haya recogido el vehículo.
                reservaActual.Estado = Estado.NoPresentado;
                // ====================================
                // 5. Actualización del estado del vehículo
                // ====================================
                // Hay que soltar el vehículo cuando ya no tengan reservas activas
                if (reservaActual.Vehiculo is not null && reservaActual.Vehiculo.Estado == EstadoEnum.Reservado)
                {
                    var existenReservasActivas = await _repository.ExistsReservasActivasAsync(reservaActual.VehiculoId!, reservaActual.Id, ct);

                    var nuevoEstadoVehiculo = existenReservasActivas
                        ? EstadoEnum.Reservado
                        : EstadoEnum.Disponible;
                    // Actualizamos el vehículo únicamente si la transición
                    // de estado está permitida.
                    if (reservaActual.Vehiculo.Estado.PuedeTransicionarA(nuevoEstadoVehiculo))
                        await _vehiculoRepository.UpdateEstado(reservaActual.VehiculoId!, nuevoEstadoVehiculo, ct);
                }
                // ====================================
                // 6. Cálculo de la penalización y creación de la devolución
                // ====================================
                // Se calcula el importe a devolver, restandole un día como penalización
                var diasAlquiler = reservaActual.CalcularDiasAlquiler();
                if (diasAlquiler <= 0) throw new InvalidOperationException($"Número de días no válido en la reserva {reservaActual.Id}.");
                var importeDevolver = reservaActual.PrecioTotal - (reservaActual.PrecioTotal / diasAlquiler);

                // Creamos la operación de devolución parcial correspondiente.
                var pagoResponse = await _pagoService.CrearPagoAsync(reservaActual.Id, importeDevolver, TipoOperacionPago.DevolucionParcial);

                // Si no se puede crear la devolución, revertimos los cambios
                // realizados en la transacción y continuamos con la siguiente reserva.
                if (pagoResponse.IsFailure)
                {
                    await _unitOfWork.RollbackTransactionAsync(ct);
                    _logger.LogWarning("[BACKGROUND-RESERVAS] No se pudo crear la devolución de la reserva {Codigo}.", reservaActual.CodigoRefencia);
                    continue;
                }
                // Conservamos la reserva procesada para ejecutar las notificaciones
                // una vez que los cambios hayan sido confirmados.
                reservaProcesada = reservaActual;
                // ====================================
                // 7. Guardado y confirmación de los cambios
                // ====================================
                // Guardamos los cambios de la reserva, el vehículo y el pago,
                // y confirmamos la transacción de PostgreSQL.
                await _unitOfWork.SaveChangesAsync(ct);
                await _unitOfWork.CommitTransactionAsync(ct);
                _logger.LogInformation("[BACKGROUND-RESERVAS] Reserva {Codigo} marcada como NoPresentado.", reservaActual.CodigoRefencia);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[BACKGROUND-RESERVAS] Error al procesar la reserva {Id}.", reserva.Id);
                await _unitOfWork.RollbackTransactionAsync(ct);
                continue;
            }
            // ====================================
            // 8. Ejecución de eventos y notificaciones
            // ====================================
            // Las notificaciones se ejecutan después de confirmar la transacción
            // para evitar comunicar cambios que todavía no se han guardado.
            // Notificamos al cliente mediante SignalR que no se ha presentado
            // a recoger el vehículo y que su reserva ha cambiado de estado.
            await SignalREvents(reservaProcesada!, reservaProcesada!.Cliente!, "Actualizada", "No te has presentado a recoger tu reserva.",
                new
                {
                    reservaProcesada.FechaRecogida,
                    reservaProcesada.FechaDevolucion,
                    Estado = reservaProcesada.Estado
                });
            await NotificarByEmailCambioEstadoAsync(reservaProcesada, Estado.NoPresentado, ct);
        }
    }
    /// <inheritdoc cref="IReservaService.ProcesarDevolucionesTardiasAsync(CancellationToken)"/>
    public async Task ProcesarDevolucionesTardiasAsync(
        CancellationToken ct = default)
    {
        var ahoraUtc = DateTime.UtcNow;

        var reservas = await _repository.GetReservasConDevolucionTardiaAsync(
            ahoraUtc, ct);

        foreach (var reserva in reservas)
        {
            // Calcular los días de retraso 
            var diasRetraso = (int)Math.Ceiling((DateTime.UtcNow - reserva.FechaDevolucion).TotalDays);
            // calcular el importe por días, apartir de las lineas con importe diario
            var importeDiario = reserva.Lineas
                .Where(l => l.TipoPrecio == TipoPrecio.Diario)
                .Sum(l => l.PrecioUnitario);
            var importeAdicional = diasRetraso * importeDiario;
            // Crear o actualizar el pago tardío.
            var pago = await _pagoService.CrearOActualizarPagoTardioAsync(
                reserva.Id,
                importeAdicional,
                ct);
            // Anotar incidencia
            var incidencia = new IncidenciaReserva(
                reserva.Id,
                reserva.CodigoRefencia ?? string.Empty,
                reserva.ClienteId,
                reserva.Cliente!.Nombre,
                reserva.Cliente.Usuario!.Email!,
                reserva.VehiculoId!,
                TipoIncidencia.DevolucionTardia,
                "El vehículo no ha sido devuelto en la fecha prevista.",
                ahoraUtc
            );
            _incidenciaService.Add(incidencia);
        }
    }
    /// <inheritdoc cref="IReservaService.ProcesarVehiculosNoDisponiblesAsync(CancellationToken)"/>
    public async Task ProcesarVehiculosNoDisponiblesAsync(
        CancellationToken ct = default)
    {
        var ahora = DateTime.UtcNow;

        var reservas = await _repository.GetReservasConVehiculoNoDisponibleAsync(ahora, ahora.AddHours(3), ct);
        foreach (var reserva in reservas)
        {
            var incidencia = new IncidenciaReserva(
                reserva.Id,
                reserva.CodigoRefencia ?? string.Empty,
                reserva.ClienteId,
                reserva.Cliente!.Nombre,
                reserva.Cliente.Usuario!.Email!,
                reserva.VehiculoId!,
                TipoIncidencia.VehiculoNoDisponible,
                "El vehículo reservado todavía se encuentra en alquiler."
            );

            _incidenciaService.Add(incidencia);
        }
    }

    /// <inheritdoc cref="IReservaService.ProcesarReservasPendientesAsync(CancellationToken)"/>
    public async Task ProcesarReservasPendientesDePagoAsync(
        CancellationToken ct = default)
    {
        // ====================================
        // 1. Obtener reservas pendientes de pago
        // ====================================
        var reservas = await _repository.GetReservasPendientesDePagoAsync(ct);

        if (reservas.Count == 0)
        {
            _logger.LogInformation("No hay reservas pendientes de pago para procesar.");
            return;
        }
        // ====================================
        // 2. Identificar las reservas caducadas
        // ====================================
        var ahora = DateTime.UtcNow;
        var reservasCaducadas = reservas
            .Where(r => r.FechaExpiracionPago <= ahora)
            .ToList();
        if (reservasCaducadas.Count == 0)
        {
            _logger.LogInformation("No se han encontrado reservas con el plazo de pago expirado.");
            return;
        }
        // ====================================
        // 3. Actualizar el estado de las reservas
        // ====================================
        foreach (var reserva in reservasCaducadas)
        {
            if (reserva.Estado.PuedeTransicionarA(Estado.Caducada))
            {
                reserva.Estado = Estado.Caducada;
            }
        }
        // ====================================
        // 4. Persistir los cambios
        // ====================================
        await _unitOfWork.SaveChangesAsync(ct);
        _logger.LogInformation("Se han actualizado {Cantidad} reservas al estado Caducada.", reservasCaducadas.Count);
        // ====================================
        // 5. Notificar a los clientes
        // ====================================
        foreach (var reserva in reservasCaducadas)
        {
            await _notificationService.NotifyUserAsync(
                reserva.Cliente!.IdUsuario.ToString(),
                new ResourceNotification<string>
                {
                    Resource = "Reserva",
                    Action = "Caducada",
                    ResourceId = reserva.CodigoRefencia!,
                    Message = "Tu reserva ha caducado porque ha expirado el tiempo de pago.",
                    Data = new
                    {
                        reserva.CodigoRefencia,
                        reserva.FechaRecogida,
                        reserva.Vehiculo!.Matricula,
                        reserva.Estado
                    },
                    CreatedAt = ahora
                });
            // Notificación por correo electrónico
            await NotificarByEmailCambioEstadoAsync(reserva, Estado.Caducada, ct);
        }
    }


    /// =========================================================
    /// NOTIFICACIONES POR EMAIL
    /// =========================================================
    /// <summary>
    /// Notifica al cliente por correo electrónico sobre el cambio de estado de la reserva 
    /// gracias a la información del usuario y del cliente obtenida de los servicios correspondientes.
    /// dependiendo del nuevo estado, se envía un mensaje diferente al cliente. 
    /// </summary>
    /// <param name="reserva"></param>
    /// <param name="nuevoEstado"></param>
    /// <param name="ct"></param>
    /// <returns></returns>
    private async Task NotificarByEmailCambioEstadoAsync(
        Reserva reserva,
        Estado nuevoEstado,
        CancellationToken ct = default,
        byte[]? Attachment = null,
        string? AttachmentFileName = null)
    {
        Console.WriteLine($"Notificando por correo electrónico el cambio de estado de la reserva {reserva.CodigoRefencia} a {nuevoEstado}.");
        // obtenemos el cliente para obtener su nombre y el usuario para obtener su email
        var cliente = await _clienteRepository.FindByIdAsync(reserva.ClienteId, ct);
        if (cliente is null)
        {
            _logger.LogWarning(
                "No se pudo encontrar el cliente con ID {ClientId} para enviar notificación de cambio de estado.",
                reserva.ClienteId);
            return;
        }

        var usuario = await _usuarioService.GetByIdAsync(cliente.IdUsuario, ct); // comprobamos si existe el cliente y el usuario para enviarle el email
        
        if (usuario.IsFailure)
        {
            _logger.LogWarning(
                "No se pudo encontrar el usuario con ID {UserId} para enviar notificación de cambio de estado.",
                reserva.ClienteId);
            return;
            
        }
        var campos = new Dictionary<string, string> // campos para el email
        {
            { "Titulo", "" },
            { "MensajeEstado", "" },
            { "Mensaje", "" },
            { "tipoAviso", "" }

        };
        switch (nuevoEstado) // depende del estado se notifica diferente al cliente, con un mensaje distinto
        {
            case Estado.Caducada:
                campos["Titulo"] = "Reserva Caducada";
                campos["MensajeEstado"] = "Su reserva ha caducado.";
                campos["Mensaje"] = "Lamentablemente, su reserva ha caducado debido a la falta de pago. Por favor, realice una nueva reserva si desea continuar con el alquiler.";
                campos["tipoAviso"] = TipoAvisoEmail.Advertencia.ToString();
                break;
            case Estado.NoPresentado:
                campos["Titulo"] = "Reserva No Presentada";
                campos["MensajeEstado"] = "No se ha presentado para recoger su reserva.";
                campos["Mensaje"] = "Lamentablemente, no se ha presentado para recoger su reserva. Se le devolvera el importe menos un día como penalización. Por favor, póngase en contacto con nosotros si tiene alguna pregunta o desea realizar una nueva reserva.";
                campos["tipoAviso"] = TipoAvisoEmail.Advertencia.ToString();
                break;
            case Estado.Pendiente:
                campos["Titulo"] = "Reserva Pendiente de Pago";
                campos["MensajeEstado"] = "Su reserva está pendiente de pago.";
                campos["Mensaje"] = "Por favor, complete el pago en los próximos 30 minutos para confirmar su reserva."; 
                campos["tipoAviso"] = TipoAvisoEmail.Advertencia.ToString();
                break;
            case Estado.Confirmada:
                campos["Titulo"] = "Reserva Confirmada";
                campos["MensajeEstado"] = "Su reserva ha sido confirmada.";
                campos["Mensaje"] = "Gracias por elegirnos. Su reserva está confirmada y lista para ser recogida.";
                campos["tipoAviso"] = TipoAvisoEmail.Exito.ToString();
                break;
            case Estado.EnCurso:
                campos["Titulo"] = "Reserva en Curso";
                campos["MensajeEstado"] = "Su reserva está en curso.";
                campos["Mensaje"] = "Disfrute de su vehículo. Recuerde devolverlo a tiempo.";
                campos["tipoAviso"] = TipoAvisoEmail.Info.ToString();
                break;
            case Estado.Finalizada:
                campos["Titulo"] = "Reserva Finalizada";
                campos["MensajeEstado"] = "Su reserva ha finalizado.";
                campos["Mensaje"] = "Gracias por utilizar nuestro servicio. Esperamos verle pronto. Adjuntamos un código qr para que pueda dejarnos una reseña. Muchas gracias";
                campos["tipoAviso"] = TipoAvisoEmail.Info.ToString();

                Attachment = QrGenerator.GenerarQr(
                    $"https://tu-dominio.com/reservas/{reserva.CodigoRefencia}");

                AttachmentFileName = "reserva-qr.png";
                break;
            case Estado.Cancelada:
                campos["Titulo"] = "Reserva Cancelada";
                campos["MensajeEstado"] = "Su reserva ha sido cancelada.";
                campos["Mensaje"] = "Lamentamos que haya tenido que cancelar su reserva. El importe sera devuelto en próximas horas. Esperamos verle pronto.";
                campos["tipoAviso"] = TipoAvisoEmail.Advertencia.ToString();
                break; 
            case Estado.Modificada:
                campos["Titulo"] = "Reserva Modificada";
                campos["MensajeEstado"] = "Su reserva ha sido modificada.";
                campos["Mensaje"] = "Su reserva ha sido modificada, se adunta a continuación un archivo con el monto total.";
                campos["tipoAviso"] = TipoAvisoEmail.Advertencia.ToString();
                break;
            default:
                break;
        }
        await _notificationEmailService.EnviarAsync(
            new ReservaEstadoNotificationDto(
                usuario.Value.Email,
                cliente.Nombre,
                reserva.CodigoRefencia!,
                campos["Titulo"],
                campos["MensajeEstado"],
                campos["Mensaje"],
                TipoAviso: Enum.Parse<TipoAvisoEmail>(campos["tipoAviso"])),
                ct,
                Attachment,
                AttachmentFileName);
    }
}