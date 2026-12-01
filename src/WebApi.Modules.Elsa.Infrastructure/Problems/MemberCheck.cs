using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http;
using soft.square.net.WebApi.Contracts.Security;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Problems;

/// <summary>
/// Asking the host whether the people named as contacts are active members, which platforms from 1.0.0-preview.15 can
/// say. As with <see cref="Decisions.ApproverSupport"/>, what names the newer types is never inlined and is called only
/// after asking whether they are there: everything else in the module works without them.
/// </summary>
internal static class MemberCheck
{
    public const string OldPlatform =
        "Naming contacts needs a newer platform than this server's (1.0.0-preview.15 or later). Update the platform.";

    public static bool Available { get; } = typeof(AccessScope).Assembly
        .GetType("soft.square.net.WebApi.Contracts.Security.IUserSearch") is not null;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static async Task<IResult> SetAsync(ProblemService service, ProblemContacts contacts, HttpContext http,
        Func<ProblemResult<ProblemContacts>, IResult> answer, CancellationToken ct)
    {
        if (http.RequestServices.GetService(typeof(IUserSearch)) is not IUserSearch search)
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        try
        {
            return answer(await service.SetContactsAsync(contacts,
                async (ids, token) => (await search.SearchAsync(new UserSearchRequest(Ids: ids), token)).Items
                    .Where(u => u.Status == UserStatuses.Active).Select(u => u.UserId)
                    .ToHashSet(StringComparer.Ordinal), ct));
        }
        catch (UnauthorizedAccessException exception)
        {
            return Results.Problem(exception.Message, statusCode: StatusCodes.Status403Forbidden);
        }
        catch (UserNamesUnavailableException exception)
        {
            return Results.Problem(exception.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
