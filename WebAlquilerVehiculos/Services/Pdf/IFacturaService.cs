using WebAlquilerVehiculos.Models;

public interface IFacturaService
{
    byte[] GenerarFacturaPdf(Reserva reserva);
}