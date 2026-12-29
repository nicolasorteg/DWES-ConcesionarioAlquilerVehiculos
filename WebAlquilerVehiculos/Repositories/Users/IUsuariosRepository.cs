using APIAlquilerVehiculos.Models.Usuarios;

namespace APIAlquilerVehiculos.Repositories.Users;
public sealed record UsuarioListado(
    Usuario Usuario,
    string Nombre,
    string Apellidos,
    string TipoUsuario,
    bool IsActivo,
    string Rol);

public interface IUsuariosRepository
{   
     #region AUTH

    /// <summary>
    /// Obtiene un usuario con su email, incluyendo al Cliente y Trabajador,
    /// ignora filtros para permitir comprobar si alguna de ellas está desactivada.
    /// </summary>
    /// <param name="email">Email del usuario a buscar.</param>
    /// <param name="cancellationToken">Token para cancelar la operación asíncrona.</param>
    /// <returns>Devuelve el usuario con sus relaciones cargadas, o null si no existe.</returns>
    Task<Usuario?> GetUserForLoginAsync(string email, CancellationToken cancellationToken = default);

    /// <summary>
    /// Obtiene un usuario mediante su identificador, incluyendo Cliente y Trabajador.
    /// </summary>
    /// <param name="id">Identificador del usuario a buscar.</param>
    /// <param name="cancellationToken">Token para cancelar la operación asíncrona.</param>
    /// <returns>Devuelve el usuario con sus relaciones cargadas, o null si no existe.</returns>
    Task<Usuario?> GetUserForAuthAsync(long id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Obtiene un usuario mediante su identificador para actualizar la contraseña.
    /// </summary>
    /// <param name="id">Identificador del usuario a buscar.</param>
    /// <param name="cancellationToken">Token para cancelar la operación asíncrona.</param>
    /// <returns>Devuelve el usuario, o null si no existe.</returns>
    Task<Usuario?> GetUserForUpdatePassAsync(long id, CancellationToken cancellationToken = default);
    #endregion

    #region USERS
    /// <summary>
    /// Obtiene el número total de usuarios, incluidos los dados de baja.
    /// </summary>
    /// <param name="cancellationToken">Token para cancelar la operación asíncrona</param>
    /// <returns>Devuelve el total de usuarios</returns>
    Task<int> CountAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Recupera los usuarios paginados junto con sus perfiles y roles.
    /// </summary>
    /// <param name="page">Nº de pagina</param>
    /// <param name="size">Nº de elementos por pagina</param>
    /// <param name="cancellationToken">Token para cancelar la operación asíncrona</param>
    /// <returns>Devuelve lista de usuarios</returns>
    Task<IReadOnlyList<UsuarioListado>> GetPaginatedAsync(int page, int size, CancellationToken cancellationToken);

    /// <summary>
    /// Busca un usuario y carga sus perfiles asociados. Pero sin seguimiento de cambios
    /// </summary>
    /// <param name="id">Identificador del usuario</param>
    /// <param name="cancellationToken">Token para cancelar la operación asíncrona</param>
    /// <returns>Devuelve el usuario</returns>
    Task<Usuario?> GetByIdAsync(long id, CancellationToken cancellationToken);

    /// <summary>
    /// Busca un usuario y carga sus perfiles asociados pero esta vez si con seguimiento de cambios
    /// </summary>
    /// <param name="id">Identificador del usuario</param>
    /// <param name="cancellationToken">Token para cancelar la operación asíncrona</param>
    /// <returns>Devuelve el usuario</returns>
    Task<Usuario?> GetByIdUpdateAsync(long id, CancellationToken cancellationToken);

    /// <summary>
    /// Obtiene Rol de un usuario.
    /// </summary>
    /// <param name="id">Identificador del usuario</param>
    /// <param name="cancellationToken">Token para cancelar la operación asíncrona</param>
    /// <returns>Devuelve el nombre del rol del usuario</returns>
    Task<string> GetRolAsync(long id, CancellationToken cancellationToken);

    /// <summary>
    /// Guarda los datos
    /// </summary>
    /// <param name="cancellationToken">Token para cancelar la operación asíncrona</param>
    Task SaveChangesAsync(CancellationToken cancellationToken);
    #endregion
}