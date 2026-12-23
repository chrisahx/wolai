using System.ComponentModel.DataAnnotations;

namespace Wolai.Web.Data.Models;

public sealed class Model
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid MachineId { get; set; }
    public Machine Machine { get; set; } = null!;

    [Required, MaxLength(200)]
    public string Provider { get; set; } = "";

    [Required, MaxLength(200)]
    public string Name { get; set; } = "";

    [Range(1, 65535)]
    public int Port { get; set; }
}
