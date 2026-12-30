using WebAlquilerVehiculos.Models.Pagos;

namespace WebAlquilerVehiculos.Services.Pagos;

public interface IPasarelaPago
{
    Task<ResultadoPasarela> ProcesarPagoAsync(
        string numeroTarjeta,
        decimal importe,
        CancellationToken ct = default);
}