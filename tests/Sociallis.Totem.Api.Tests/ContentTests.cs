using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Sociallis.Totem.Api.Content;
using Sociallis.Totem.Api.Terminals;

namespace Sociallis.Totem.Api.Tests;

public sealed class ContentTests
{
    private const string AdminToken = "demo-admin-sociallis-token-local";
    private const string TerminalToken = "demo-terminal-sociallis-token-local";
    private const string IntegrationToken = "demo-integration-sociallis-token-local";
    private const string NoticeAdminPath = "/api/v1/admin/entidades/1/avisos";
    private const string ScheduleAdminPath = "/api/v1/admin/entidades/1/programacao";
    private const string SchedulePublicPath = "/api/v1/entidades/1/programacao";
    private static readonly byte[] Jpeg = Convert.FromBase64String(
        "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcp" +
        "LDAxNDQ0Hyc5PTgyPC4zNDL/2wBDAQkJCQwLDBgNDRgyIRwhMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIy" +
        "MjIyMjIyMjIyMjIyMjL/wAARCAACAAIDASIAAhEBAxEB/8QAFQABAQAAAAAAAAAAAAAAAAAAAAf/xAAUEAEAAAAAAAAAAAAA" +
        "AAAAAAAA/8QAFAEBAAAAAAAAAAAAAAAAAAAAAP/EABQRAQAAAAAAAAAAAAAAAAAAAAD/2gAMAwEAAhEDEQA/AL+AD//Z");

    [Fact]
    public async Task AdministrationPublishesEditsAndRemovesNotices()
    {
        await using var factory = new TotemApiFactory();
        using var admin = factory.CreateClient();
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", AdminToken);
        using var publicClient = factory.CreateClient();
        const string publicPath = "/api/v1/entidades/1/avisos";
        var notice = new NoticeRequest("Horário especial", "Confira a programação do feriado.");

        using var unauthorized = await publicClient.PostAsJsonAsync(NoticeAdminPath, notice);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        using var created = await admin.PostAsJsonAsync(NoticeAdminPath, notice);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var published = await created.Content.ReadFromJsonAsync<Notice>();
        Assert.NotNull(published);
        Assert.Equal($"{NoticeAdminPath}/{published.Id}", created.Headers.Location?.AbsolutePath);

        using var duplicate = await admin.PostAsJsonAsync(NoticeAdminPath, notice);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal(published, Assert.Single((await publicClient.GetFromJsonAsync<Notice[]>(publicPath))!));

        var updated = notice with { Descricao = "Confira o horário atualizado." };
        using var changed = await admin.PutAsJsonAsync($"{NoticeAdminPath}/{published.Id}", updated);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        var actual = await publicClient.GetFromJsonAsync<Notice>($"{publicPath}/{published.Id}");
        Assert.Equal(updated.Descricao, actual?.Descricao);

        using var removed = await admin.DeleteAsync($"{NoticeAdminPath}/{published.Id}");
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        using var missing = await publicClient.GetAsync($"{publicPath}/{published.Id}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task ScheduleImagesAreStoredInTwoEntitySpecificSlots()
    {
        await using var factory = new TotemApiFactory();
        using var admin = factory.CreateClient();
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", AdminToken);
        using var publicClient = factory.CreateClient();
        using var otherEntity = await admin.PutAsJsonAsync("/api/v1/admin/entidades/91", new EntityRequest("Outra entidade"));
        Assert.Equal(HttpStatusCode.OK, otherEntity.StatusCode);

        using var invalid = await UploadSchedule(admin, 1, [0xff, 0xd8, 0xff, 0xd9]);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var first = await UploadSchedule(admin, 1, Jpeg);
        using var second = await UploadSchedule(admin, 2, Jpeg);
        using var third = await UploadSchedule(admin, 3, Jpeg);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, third.StatusCode);

        var slots = await publicClient.GetFromJsonAsync<ScheduleResponse[]>(SchedulePublicPath);
        Assert.NotNull(slots);
        Assert.Equal(new[] { 1, 2 }, slots.Select(slot => slot.Posicao));
        Assert.Equal($"{SchedulePublicPath}/1", slots[0].ImagemUrl);
        using var image = await publicClient.GetAsync(slots[0].ImagemUrl);
        Assert.Equal(HttpStatusCode.OK, image.StatusCode);
        Assert.Equal("image/jpeg", image.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Jpeg, await image.Content.ReadAsByteArrayAsync());
        Assert.NotNull(image.Headers.ETag);

        using var request = new HttpRequestMessage(HttpMethod.Get, slots[0].ImagemUrl);
        request.Headers.IfNoneMatch.Add(image.Headers.ETag);
        using var cached = await publicClient.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotModified, cached.StatusCode);
        using var wrongEntity = await publicClient.GetAsync("/api/v1/entidades/91/programacao/1");
        Assert.Equal(HttpStatusCode.NotFound, wrongEntity.StatusCode);

        using var removed = await admin.DeleteAsync($"{ScheduleAdminPath}/1");
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        var remaining = Assert.Single((await publicClient.GetFromJsonAsync<ScheduleResponse[]>(SchedulePublicPath))!);
        Assert.Equal(2, remaining.Posicao);
    }

    [Fact]
    public async Task TerminalAndLegacyReadsReflectEntityConfigurationWithoutExposingSitef()
    {
        await using var factory = new TotemApiFactory();
        using var admin = factory.CreateClient();
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", AdminToken);
        using var terminal = factory.CreateClient();
        terminal.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TerminalToken);
        using var legacy = factory.CreateClient();
        legacy.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IntegrationToken);

        using var entity = await admin.PutAsJsonAsync("/api/v1/admin/entidades/91", new EntityRequest("Nova entidade"));
        Assert.Equal(HttpStatusCode.OK, entity.StatusCode);
        var config = new TerminalRequest(91, "Recepção", "sitef.example.invalid", "LOJA0001", "TERM0001", "OPERADOR");
        using var configured = await admin.PutAsJsonAsync("/api/v1/admin/terminais/demo", config);
        Assert.Equal(HttpStatusCode.OK, configured.StatusCode);
        using var reusedByAnother = await admin.PutAsJsonAsync("/api/v1/admin/terminais/duplicado", config with { SitefHost = "SITEF.EXAMPLE.INVALID" });
        Assert.Equal(HttpStatusCode.Conflict, reusedByAnother.StatusCode);

        using var context = await terminal.GetAsync("/api/v1/terminal");
        Assert.Equal(HttpStatusCode.OK, context.StatusCode);
        var json = await context.Content.ReadAsStringAsync();
        Assert.DoesNotContain("sitef", json, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(new TerminalContext("demo", 91, "Recepção"), await context.Content.ReadFromJsonAsync<TerminalContext>());
        var listed = await legacy.GetFromJsonAsync<LegacyEntityResponse[]>("/totemApi/Home/ListarEntidades");
        Assert.Contains(new LegacyEntityResponse(91, "Nova entidade"), listed!);

        using var deactivated = await admin.PutAsJsonAsync("/api/v1/admin/entidades/91", new EntityRequest("Nova entidade", false));
        Assert.Equal(HttpStatusCode.OK, deactivated.StatusCode);
        using var inactive = await terminal.GetAsync("/api/v1/terminal");
        Assert.Equal(HttpStatusCode.NotFound, inactive.StatusCode);
    }

    private static async Task<HttpResponseMessage> UploadSchedule(HttpClient client, int position, byte[] bytes)
    {
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        return await client.PutAsync($"{ScheduleAdminPath}/{position}", content);
    }
}
