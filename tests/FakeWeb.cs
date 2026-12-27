using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.Extensions.Logging;

namespace MediaHub.Tests;

/// <summary>Un faux TMDB, MusicBrainz et Wikipédia sur la boucle locale : il note chaque adresse et rend ce qu'on a prévu pour elle, 404 pour le reste.</summary>
internal sealed class FakeWeb : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentDictionary<string, (int Status, byte[] Body)> _answers = [];
    private readonly ConcurrentQueue<(string Address, string? Authorization)> _asked = [];

    private FakeWeb()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(x => x.Listen(IPAddress.Loopback, 0));
        _app = builder.Build();
        _app.Run(async context =>
        {
            string address = context.Request.GetEncodedPathAndQuery();
            _asked.Enqueue((address, context.Request.Headers.Authorization));
            await Gate.WaitAsync(context.RequestAborted);
            Gate.Release();
            (context.Response.StatusCode, byte[] body) = _answers.GetValueOrDefault(address.Split('?')[0], (404, []));
            context.Response.ContentLength = body.Length;
            await context.Response.Body.WriteAsync(body);
        });
    }

    /// <summary>Prise par un essai, aucune réponse ne part avant qu'il la rende.</summary>
    public SemaphoreSlim Gate { get; } = new(1);

    public Uri Address => new(_app.Urls.Single());

    /// <summary>Les adresses demandées : `/hôte/chemin?paramètres`, telles que reçues.</summary>
    public string[] Asked => [.. _asked.Select(x => x.Address)];

    public string?[] Authorizations => [.. _asked.Select(x => x.Authorization)];

    public static async Task<FakeWeb> StartAsync()
    {
        var web = new FakeWeb();
        await web._app.StartAsync(TestContext.Current.CancellationToken);

        return web;
    }

    /// <summary>Ce que rend ce chemin, quels que soient les paramètres.</summary>
    public void Answer(string path, string body, int status = 200) => _answers[path] = (status, Encoding.UTF8.GetBytes(body));

    public void Tmdb(string path, string body, int status = 200) => Answer($"/api.themoviedb.org/3/{path}", body, status);

    public void Forget() => _asked.Clear();

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}
