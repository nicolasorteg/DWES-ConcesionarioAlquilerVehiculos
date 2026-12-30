using WebAlquilerVehiculos.Dtos.Email;

namespace WebAlquilerVehiculos.Services.Email;

public interface INotificationEmailService
{
    Task EnviarAsync(IEmailNotificacionDto dto, CancellationToken ct = default, byte[]? pdf = null, string? pdfFileName = null);
}