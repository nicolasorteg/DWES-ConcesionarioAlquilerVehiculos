namespace WebAlquilerVehiculos.Dtos.Taller;

public record AbrirParteRequestDto(
    string VehiculoId,
    string Descripcion);