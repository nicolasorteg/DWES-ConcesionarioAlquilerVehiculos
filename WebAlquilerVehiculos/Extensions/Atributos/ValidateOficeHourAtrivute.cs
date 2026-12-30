using Microsoft.AspNetCore.Mvc;

namespace WebAlquilerVehiculos.Extensions.Atributos;

public class ValidateOficeHourAtrivute() : TypeFilterAttribute(typeof(ValidateOficeHoursExtension));