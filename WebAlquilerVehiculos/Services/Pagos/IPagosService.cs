using WebAlquilerVehiculos.DTOs.Pagos;
using CSharpFunctionalExtensions;
using WebAlquilerVehiculos.Errors.Common;
using WebAlquilerVehiculos.Models;

namespace WebAlquilerVehiculos.Services.Pagos;

public interface IPagoService
{
    Task<Result<PagoResponseDto, DomainError>> CrearPagoAsync(long reservaId, decimal importe, TipoOperacionPago tipoOperacion, CancellationToken ct = default);

    Task<Result<PagoResponseDto, DomainError>> ProcesarPagoAsync(long reservaId, ProcesarPagoRequestDto request, CancellationToken ct = default);

    Task<Result<PagoResponseDto, DomainError>> CrearOActualizarPagoTardioAsync(long reservaId, decimal importeAdicional, CancellationToken ct = default);
        
}