using System.ComponentModel.DataAnnotations;

namespace Wolai.Web.Data.Models;

public sealed class Model
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid InferenceProviderId { get; set; }
    public InferenceProvider InferenceProvider { get; set; } = null!;

    [Required, MaxLength(200)]
    public string Name { get; set; } = "";

}
