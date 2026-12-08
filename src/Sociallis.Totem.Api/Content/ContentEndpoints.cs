using System.Security.Cryptography;
using Microsoft.Net.Http.Headers;
using Sociallis.Totem.Api.Security;

namespace Sociallis.Totem.Api.Content;

public sealed record NoticeRequest(string? Titulo, string? Descricao);

public sealed record ScheduleResponse(int Posicao, DateTimeOffset AtualizadoEm, string ImagemUrl);

public static class ContentEndpoints
{
    private const int MaximumImageBytes = 5 * 1024 * 1024;
    private const string PublicBasePath = "/api/v1/entidades";
    private const string AdminBasePath = "/api/v1/admin/entidades";

    public const string Schema = """
        CREATE TABLE IF NOT EXISTS notices (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            entity_id INTEGER NOT NULL REFERENCES entities(id),
            title TEXT NOT NULL COLLATE NOCASE,
            description TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            UNIQUE(entity_id, title)
        );

        CREATE TABLE IF NOT EXISTS schedule_images (
            entity_id INTEGER NOT NULL REFERENCES entities(id),
            slot INTEGER NOT NULL CHECK (slot IN (1, 2)),
            image BLOB NOT NULL,
            updated_at TEXT NOT NULL,
            PRIMARY KEY(entity_id, slot)
        );
        """;

    public static IServiceCollection AddTotemContent(this IServiceCollection services) =>
        services.AddSingleton<ContentStore>();

    public static IEndpointRouteBuilder MapContentEndpoints(this IEndpointRouteBuilder routes)
    {
        var content = routes.MapGroup(PublicBasePath + "/{entidadeId:int}")
            .AllowAnonymous()
            .WithTags("Conteúdo do totem");
        content.MapGet("/avisos", (int entidadeId, ContentStore store) =>
            store.ListNotices(entidadeId, forAdministration: false));
        content.MapGet("/avisos/{avisoId:long}", (int entidadeId, long avisoId, ContentStore store) =>
            store.GetNotice(entidadeId, avisoId, forAdministration: false));
        content.MapGet("/programacao", (int entidadeId, ContentStore store) =>
            store.ListSchedule(entidadeId, forAdministration: false)
                .Select(slot => ToScheduleResponse(entidadeId, slot, PublicBasePath)).ToArray());
        content.MapGet("/programacao/{posicao:int}", (int entidadeId, int posicao, HttpContext context, ContentStore store) =>
                ReadImage(entidadeId, posicao, context, store, forAdministration: false))
            .Produces(200, contentType: "image/jpeg");

        var admin = routes.MapGroup(AdminBasePath + "/{entidadeId:int}")
            .RequireAuthorization(TotemPolicies.Admin)
            .WithTags("Administração de conteúdo");
        admin.MapGet("/avisos", (int entidadeId, ContentStore store) =>
            store.ListNotices(entidadeId, forAdministration: true));
        admin.MapGet("/avisos/{avisoId:long}", (int entidadeId, long avisoId, ContentStore store) =>
                store.GetNotice(entidadeId, avisoId, forAdministration: true))
            .WithName("AdminLerAviso");
        admin.MapPost("/avisos", (int entidadeId, NoticeRequest request, ContentStore store) =>
        {
            var (title, description) = ValidateNotice(request);
            var notice = store.SaveNotice(entidadeId, null, title, description);
            return TypedResults.CreatedAtRoute(notice, "AdminLerAviso", new { entidadeId, avisoId = notice.Id });
        });
        admin.MapPut("/avisos/{avisoId:long}", (int entidadeId, long avisoId, NoticeRequest request, ContentStore store) =>
        {
            var (title, description) = ValidateNotice(request);
            return store.SaveNotice(entidadeId, avisoId, title, description);
        });
        admin.MapDelete("/avisos/{avisoId:long}", (int entidadeId, long avisoId, ContentStore store) =>
        {
            store.DeleteNotice(entidadeId, avisoId);
            return TypedResults.NoContent();
        });

        admin.MapGet("/programacao", (int entidadeId, ContentStore store) =>
            store.ListSchedule(entidadeId, forAdministration: true)
                .Select(slot => ToScheduleResponse(entidadeId, slot, AdminBasePath)).ToArray());
        admin.MapGet("/programacao/{posicao:int}", (int entidadeId, int posicao, HttpContext context, ContentStore store) =>
                ReadImage(entidadeId, posicao, context, store, forAdministration: true))
            .Produces(200, contentType: "image/jpeg");
        admin.MapPut("/programacao/{posicao:int}", SaveScheduleAsync)
            .Accepts<Stream>("image/jpeg")
            .Produces<ScheduleResponse>();
        admin.MapDelete("/programacao/{posicao:int}", (int entidadeId, int posicao, ContentStore store) =>
        {
            ValidateSchedulePosition(posicao);
            store.DeleteScheduleImage(entidadeId, posicao);
            return TypedResults.NoContent();
        });

        return routes;
    }

    private static (string Title, string Description) ValidateNotice(NoticeRequest request)
    {
        var title = request.Titulo?.Trim();
        var description = request.Descricao?.Trim();
        if (string.IsNullOrEmpty(title) || title.Length > 160 || title.Any(char.IsControl))
            throw new ApiException(400, "titulo_invalido", "Informe um título de até 160 caracteres.");
        if (string.IsNullOrEmpty(description) || description.Length > 20_000 || description.Contains('\0'))
            throw new ApiException(400, "descricao_invalida", "Informe uma descrição de até 20.000 caracteres.");
        return (title, description);
    }

    private static ScheduleResponse ToScheduleResponse(int entityId, ScheduleSlot slot, string basePath) =>
        new(slot.Posicao, slot.AtualizadoEm, $"{basePath}/{entityId}/programacao/{slot.Posicao}");

    private static IResult ReadImage(int entityId, int slot, HttpContext context, ContentStore store, bool forAdministration)
    {
        ValidateSchedulePosition(slot);
        var image = store.GetScheduleImage(entityId, slot, forAdministration);
        context.Response.Headers.XContentTypeOptions = "nosniff";
        context.Response.Headers.CacheControl = forAdministration ? "private, no-store" : "no-cache";
        var tag = new EntityTagHeaderValue($"\"{Convert.ToHexString(SHA256.HashData(image.Bytes))}\"");
        return Results.File(image.Bytes, "image/jpeg", lastModified: image.UpdatedAt, entityTag: tag);
    }

    private static async Task<ScheduleResponse> SaveScheduleAsync(
        int entidadeId, int posicao, HttpRequest request, ContentStore store, CancellationToken cancellationToken)
    {
        ValidateSchedulePosition(posicao);
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType) ||
            !string.Equals(mediaType.MediaType.Value, "image/jpeg", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(415, "tipo_de_imagem_invalido", "Envie a imagem como image/jpeg.");
        if (request.ContentLength > MaximumImageBytes)
            throw ImageTooLarge();

        using var image = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int length;
        while ((length = await request.Body.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (image.Length + length > MaximumImageBytes)
                throw ImageTooLarge();
            image.Write(buffer, 0, length);
        }

        if (!HasJpegFrame(image.GetBuffer().AsSpan(0, (int)image.Length)))
            throw new ApiException(400, "imagem_jpeg_invalida", "Envie um arquivo JPEG válido.");
        var slot = store.SaveScheduleImage(entidadeId, posicao, image.ToArray());
        return ToScheduleResponse(entidadeId, slot, AdminBasePath);
    }

    private static ApiException ImageTooLarge() =>
        new(413, "imagem_muito_grande", "A imagem deve ter até 5 MiB.");

    private static void ValidateSchedulePosition(int position)
    {
        if (position is not (1 or 2))
            throw new ApiException(400, "posicao_invalida", "A posição da imagem deve ser 1 ou 2.");
    }

    private static bool HasJpegFrame(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 8 || bytes[0] != 0xff || bytes[1] != 0xd8 || bytes[^2] != 0xff || bytes[^1] != 0xd9)
            return false;

        var hasFrame = false;
        var index = 2;
        while (index < bytes.Length - 2 && bytes[index++] == 0xff)
        {
            while (index < bytes.Length && bytes[index] == 0xff)
                index++;
            if (index + 2 >= bytes.Length)
                return false;

            var marker = bytes[index++];
            var length = (bytes[index] << 8) | bytes[index + 1];
            if (length < 2 || index + length > bytes.Length - 2)
                return false;
            if (marker is >= 0xc0 and <= 0xcf and not (0xc4 or 0xc8 or 0xcc))
                hasFrame = length >= 11 && (bytes[index + 3] != 0 || bytes[index + 4] != 0) &&
                    (bytes[index + 5] != 0 || bytes[index + 6] != 0);
            if (marker == 0xda)
                return hasFrame && length >= 8 && index + length < bytes.Length - 2;
            index += length;
        }

        return false;
    }
}
