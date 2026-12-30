using WebAlquilerVehiculos.Errors.Common;
using WebAlquilerVehiculos.Errors.Pagos;
using WebAlquilerVehiculos.Repositories.Pagos;
using CSharpFunctionalExtensions;
using WebAlquilerVehiculos.Reservas;
using WebAlquilerVehiculos.Models;

public class ReservaEstadoUpdater(
    IPagoRepository _pagoRepository,
    IReservaRepository _reservaRepository,
    IUnitOfWork _unitOfWork
) : IReservaEstadoUpdater
{
    public async Task<Result<bool, DomainError>> ConfirmarReservaAsync(
        long reservaId,
        CancellationToken ct = default)
    {
        var reserva = await _pagoRepository.GetReservaByIdAsync(reservaId, ct);

        if (reserva is null)
            return Result.Failure<bool, DomainError>(
                PagoErrors.ReservaNotFound(reservaId));

        reserva.Estado = Estado.Confirmada;

        await _unitOfWork.SaveChangesAsync(ct);

        return Result.Success<bool, DomainError>(true);
    }
}