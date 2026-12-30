
using System.ComponentModel.DataAnnotations;

namespace WebAlquilerVehiculos.DTOs.Pagos;


public class ProcesarPagoRequestDto
{
    public string NumeroTarjeta { get; set; } = string.Empty;
}