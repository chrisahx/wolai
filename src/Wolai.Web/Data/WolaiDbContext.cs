using Microsoft.EntityFrameworkCore;

namespace Wolai.Web.Data;

public class WolaiDbContext(DbContextOptions<WolaiDbContext> options) : DbContext(options)
{
}
