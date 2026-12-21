using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace AngryMonkey.CloudLogin.API.Controllers;

/// <summary>
/// Binds a value from the path on an action's new address and from the query on its old one. Without it, <c>[ApiController]</c>
/// reads a value named in any of the action's routes from the path only, and the old address would receive an empty id.
/// </summary>
[AttributeUsage(AttributeTargets.Parameter)]
internal sealed class FromRouteOrQueryAttribute : Attribute, IBindingSourceMetadata
{
    public BindingSource BindingSource => BindingSource.ModelBinding;
}
