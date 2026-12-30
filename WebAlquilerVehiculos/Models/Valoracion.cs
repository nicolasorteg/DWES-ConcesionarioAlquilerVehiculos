using WebAlquilerVehiculos.Models;
using WebAlquilerVehiculos.Models.Usuarios;

namespace WebAlquilerVehiculos.ratings.models;

public class Valoracion
{
    public string Id { set; get; }
    public int Puntuacion { set; get; }
    public long ReservaId {get; set;}
    public Cliente  Cliente { set; get; }
    public Vehiculo Vehiculo { set; get; }
    public string Texto { set; get; } = string.Empty;
    public DateTime? Createdfecha { set; get; }
    public DateTime? UpdateFecha { set; get;}
    public  DateTime? DeletedAt {get; set;}
    public bool Activo { get; set; }
}