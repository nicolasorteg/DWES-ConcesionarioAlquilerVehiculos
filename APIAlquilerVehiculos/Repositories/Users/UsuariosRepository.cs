using APIAlquilerVehiculos.Models.Usuarios;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace APIAlquilerVehiculos.Repositories.Users;

public class UsuariosRepository(UserManager<Usuario> userManager) : IUsuariosRepository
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
}