using AngryMonkey.CloudMate;
using Microsoft.Extensions.Configuration;

var builder = new ConfigurationBuilder()
    .SetBasePath(Directory.GetCurrentDirectory())
    .AddJsonFile("appconfig.json", optional: false, reloadOnChange: true)
    .AddUserSecrets<Program>();

IConfigurationRoot configuration = builder.Build();
string apiKey = configuration["NuGetApiKey"];

await new CloudPack(new CloudPackConfig() { NugetApiKey = apiKey })
{
    MetadataProperies =
    [
        "PropertyGroup/Authors",
        "PropertyGroup/Company",
        "PropertyGroup/AssemblyVersion",
        "PropertyGroup/FileVersion",
        "PropertyGroup/PackageIcon"
    ],
    Projects =
    [
        new CloudPackProject("CloudLogin"),
        new CloudPackProject("CloudLogin.Contracts"),
        new CloudPackProject("CloudLogin.Client"),
        new CloudPackProject("CloudLogin.Server"),
        new CloudPackProject("CloudLogin.API"),
        new CloudPackProject("CloudLogin.Components"),
        new CloudPackProject("CloudLogin.WebAssembly"),
        new CloudPackProject("CloudLogin.Web"),
        new CloudPackProject("CloudLogin.Maui"),
        new CloudPackProject("CloudLogin.Aspire"),
        new CloudPackProject("CloudLogin.Aspire.Hosting"),
        new CloudPackProject("CloudLogin.Connectors"),
    ]
}.Pack();
