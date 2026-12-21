var builder = DistributedApplication.CreateBuilder(args);

var database = builder.AddPostgres("postgres")
    .WithDataVolume()
    .AddDatabase("wolai");

builder.AddDotnetProject("web", "../Wolai.Web/Wolai.Web.csproj")
    .WithReference(database)
    .WaitFor(database);

builder.Build().Run();
