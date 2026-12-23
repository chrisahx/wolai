using System.ComponentModel.DataAnnotations;

namespace Wolai.Web.Data.Models;

public sealed class VirtualModel
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required, MaxLength(200)]
    public string Name { get; set; } = "";

    public bool Enabled { get; set; } = true;
    public ICollection<VirtualModelTarget> Targets { get; set; } = new List<VirtualModelTarget>();
}

public sealed class VirtualModelTarget
{
    public Guid VirtualModelId { get; set; }
    public VirtualModel VirtualModel { get; set; } = null!;
    public Guid ModelId { get; set; }
    public Model Model { get; set; } = null!;
}
