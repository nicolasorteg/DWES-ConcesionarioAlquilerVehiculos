using System.ComponentModel.DataAnnotations;

namespace APIAlquilerVehiculos.Dtos.Reservas.Reservas;

/// <summary>
/// Permite actualizar el estado de una reserva
/// mediante el código de referencia
/// </summary>
/// <param name="Estado"></param>
/// <param name="RowVersion"></param>
public record ReservaUpdatePagoRequestDto(
    [Required]
    long PagoId,
    [Required]
    uint RowVersion
);