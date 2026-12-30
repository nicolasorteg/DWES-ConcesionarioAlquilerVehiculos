using System.ComponentModel.DataAnnotations;

namespace WebAlquilerVehiculos.Dtos.Reservas.Reservas;
/// <summary>
/// Permite actualizar el estado de una reserva
/// mediante el código de referencia
/// </summary>
/// <param name="Estado"></param>
/// <param name="RowVersion"></param>
public record ReservaUpdateFechaRequestDto(
    DateTime FechaRecogida,
    DateTime FechaDevolucion,
    [Required]
    uint RowVersion
);