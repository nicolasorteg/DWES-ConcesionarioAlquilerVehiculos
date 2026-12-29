using APIAlquilerVehiculos.Models.Usuarios;

namespace APIAlquilerVehiculos.Repositories.Users;

public interface IUsuariosRepository
{   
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
}