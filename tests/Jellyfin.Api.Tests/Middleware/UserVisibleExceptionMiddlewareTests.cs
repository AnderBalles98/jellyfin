using System;
using Jellyfin.Api.Middleware;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Exceptions;
using Moq;
using Xunit;

namespace Jellyfin.Api.Tests.Middleware;

/// <summary>
/// Tests the decision of which exception messages ExceptionMiddleware exposes to the client.
/// </summary>
public class UserVisibleExceptionMiddlewareTests
{
    [Fact]
    public void ExposesMessage_ForUserVisibleException_EvenInProduction()
    {
        var ex = new UserVisibleException("El encoder configurado no está disponible.");

        var errorContent = ExceptionMiddleware.BuildErrorContent(ex, isDevelopment: false, CreateApplicationPaths());

        Assert.Equal("El encoder configurado no está disponible.", errorContent);
    }

    [Fact]
    public void HidesMessage_ForGenericException_InProduction()
    {
        var ex = new ArgumentException("mensaje interno con rutas del servidor");

        var errorContent = ExceptionMiddleware.BuildErrorContent(ex, isDevelopment: false, CreateApplicationPaths());

        Assert.Equal("Error processing request.", errorContent);
    }

    [Fact]
    public void ExposesMessage_ForAnyException_InDevelopment()
    {
        var ex = new ArgumentException("detalle para desarrollo");

        var errorContent = ExceptionMiddleware.BuildErrorContent(ex, isDevelopment: true, CreateApplicationPaths());

        Assert.Equal("detalle para desarrollo", errorContent);
    }

    [Fact]
    public void UserVisibleException_IsMarkedUserVisible()
    {
        // The marker type must be detectable by type so the middleware can expose only these messages.
        var ex = new UserVisibleException("msg");

        Assert.True(ex is UserVisibleException);
        Assert.Equal("msg", ex.Message);
    }

    private static IServerApplicationPaths CreateApplicationPaths()
    {
        var paths = new Mock<IServerApplicationPaths>();
        paths.SetupGet(p => p.ProgramSystemPath).Returns("/opt/jellyfin");
        paths.SetupGet(p => p.ProgramDataPath).Returns("/var/lib/jellyfin");
        return paths.Object;
    }
}
