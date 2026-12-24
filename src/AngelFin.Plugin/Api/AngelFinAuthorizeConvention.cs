using System;
using System.Linq;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Mvc.Authorization;

namespace AngelFin.Plugin.Api;

/// <summary>
/// Default authorization for the plugin's API surface: every controller in
/// <c>AngelFin.Plugin.Api</c> gets the Jellyfin <see cref="Policies.RequiresElevation"/>
/// (administrator) policy even if a new controller forgets the attribute. The
/// explicit <see cref="AuthorizeAttribute"/> on each controller is kept in
/// sync for reflection tests; the explicit allow list is empty, so all routes
/// require an authenticated administrator and a new controller is protected by
/// default.
/// </summary>
public sealed class AngelFinAuthorizeConvention : IControllerModelConvention
{
    public const string PluginControllerNamespace = "AngelFin.Plugin.Api";

    public void Apply(ControllerModel controller)
    {
        var ns = controller.ControllerType.Namespace;
        if (ns is null ||
            !(string.Equals(ns, PluginControllerNamespace, StringComparison.Ordinal) ||
              ns.StartsWith(PluginControllerNamespace + ".", StringComparison.Ordinal)))
        {
            return;
        }

        if (controller.Filters.OfType<AuthorizeAttribute>()
            .Any(a => string.Equals(a.Policy, Policies.RequiresElevation, StringComparison.Ordinal)))
        {
            return;
        }

        controller.Filters.Add(new AuthorizeFilter(Policies.RequiresElevation));
    }
}
