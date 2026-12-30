using WebAlquilerVehiculos.Dtos.Trabajadores;
using WebAlquilerVehiculos.Errors.Common;
using WebAlquilerVehiculos.Models.Usuarios;
using CSharpFunctionalExtensions;

namespace WebAlquilerVehiculos.Services.Trabajadores;

/// <summary>
/// 
/// </summary>
public interface ITrabajadorService {
    
    Task<Result<IReadOnlyList<ResponseTrabajadorDto>, DomainError>> GetAllPagedAsync(
        int page = 1, int pageSize = 10, bool incluirInactivos = false, TipoTrabajador? tipo = null);

    Task<Result<ResponseTrabajadorDto, DomainError>> GetByIdAsync(long id);

    Task<Result<ResponseTrabajadorDto, DomainError>> AddAsync(CreateTrabajadorDto dto);

    Task<Result<ResponseTrabajadorDto, DomainError>> UpdateAsync(long id, UpdateTrabajadorDto dto);

    Task<UnitResult<DomainError>> DeleteAsync(long id);
}