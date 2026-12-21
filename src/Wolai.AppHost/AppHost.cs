var builder = DistributedApplication.CreateBuilder(args);

builder.AddDotnetProject("web", "../Wolai.Web/Wolai.Web.csproj");

builder.Build().Run();
