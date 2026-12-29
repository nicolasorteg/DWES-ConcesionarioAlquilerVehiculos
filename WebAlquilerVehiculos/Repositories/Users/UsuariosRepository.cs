using APIAlquilerVehiculos.Entities;
using APIAlquilerVehiculos.Models.Usuarios;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace APIAlquilerVehiculos.Repositories.Users;

public class UsuariosRepository(UserManager<Usuario> userManager, AppDbContext dbContext) : IUsuariosRepository
{
    #region AUTH

    /// <inheritdoc />
    public async Task<Usuario?> GetUserForLoginAsync(string email, CancellationToken cancellationToken = default)
    {
        return await userManager.Users
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Include(u => u.Cliente)
            .Include(u => u.Trabajador)
            .FirstOrDefaultAsync(u => u.Email == email, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Usuario?> GetUserForAuthAsync(long id, CancellationToken cancellationToken = default)
    {
        return await userManager.Users
            .AsNoTracking()
            .Include(u => u.Cliente)
            .Include(u => u.Trabajador)
            .FirstOrDefaultAsync(u => u.Id == id, cancellationToken);
    }
    
    /// <inheritdoc />
    public async Task<Usuario?> GetUserForUpdatePassAsync(long id, CancellationToken cancellationToken = default)
    {
        return await userManager.Users
            .Include(u => u.Cliente)
            .Include(u => u.Trabajador)
            .FirstOrDefaultAsync(u => u.Id == id, cancellationToken);
    }
    #endregion

    #region USERS

    /// <inheritdoc />
    public async Task<int> CountAsync(CancellationToken cancellationToken)
    {
        return await dbContext.Users
            .IgnoreQueryFilters()
            .CountAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<UsuarioListado>> GetPaginatedAsync(int page, int size, CancellationToken cancellationToken)
    {
        var baseQuery = dbContext.Users
            .AsNoTracking()
            .IgnoreQueryFilters();
        
        return await baseQuery
            .OrderBy(u => u.Id)
            .Skip((page - 1) * size)
            .Take(size)
            .Select(u => new UsuarioListado(
                u,
                u.Cliente != null
                    ? u.Cliente.Nombre
                    : (u.Trabajador != null ? u.Trabajador.Nombre : string.Empty),
                u.Cliente != null
                    ? u.Cliente.Apellidos
                    : (u.Trabajador != null ? u.Trabajador.Apellidos : string.Empty),
                u.Cliente != null
                    ? "Cliente"
                    : (u.Trabajador != null ? "Trabajador" : "Usuario"),
                u.Cliente != null
                    ? u.Cliente.IsActivo
                    : (u.Trabajador != null ? u.Trabajador.IsActivo : true),
                (
                    from ur in dbContext.UserRoles
                    join r in dbContext.Roles on ur.RoleId equals r.Id
                    where ur.UserId == u.Id
                    select r.Name
                ).FirstOrDefault() ?? string.Empty))
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Usuario?> GetByIdAsync(long id, CancellationToken cancellationToken)
    {
        return await dbContext.Users
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Include(u => u.Cliente)
            .Include(u => u.Trabajador)
            .FirstOrDefaultAsync(u => u.Id == id, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Usuario?> GetByIdUpdateAsync(long id, CancellationToken cancellationToken)
    {
        return await dbContext.Users
            .IgnoreQueryFilters()
            .Include(u => u.Cliente)
            .Include(u => u.Trabajador)
            .FirstOrDefaultAsync(u => u.Id == id, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<string> GetRolAsync(long id, CancellationToken cancellationToken)
    {
        return await (
            from ur in dbContext.UserRoles
            join r in dbContext.Roles
                on ur.RoleId equals r.Id
            where ur.UserId == id
            select r.Name
        ).FirstOrDefaultAsync(cancellationToken) ?? string.Empty;
    }

    /// <inheritdoc />
    public async Task SaveChangesAsync(CancellationToken cancellationToken)
    {
        await dbContext.SaveChangesAsync(cancellationToken);
    }
    #endregion
}