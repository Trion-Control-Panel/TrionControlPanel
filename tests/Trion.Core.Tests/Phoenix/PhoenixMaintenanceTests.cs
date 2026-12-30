using System.Net;
using System.Text;
using Trion.Core.Services.Phoenix;

namespace Trion.Core.Tests.Phoenix;

public class PhoenixMaintenanceTests
{
    private static HttpResponseMessage Answer(HttpStatusCode code, string body = "{}") =>
        new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task A_503_that_says_maintenance_pauses_the_api_and_the_next_good_answer_ends_it()
    {
        var state = new PhoenixMaintenance();
        var changes = 0;
        state.Changed += () => changes++;

        await state.ObserveAsync(Answer(HttpStatusCode.ServiceUnavailable, """{"error":"maintenance","message":"Back at 18:00."}"""));
        Assert.Equal(PhoenixMaintenanceKind.Api, state.Kind);
        Assert.Equal("Back at 18:00.", state.Message);

        // The same answer again changes nothing
        await state.ObserveAsync(Answer(HttpStatusCode.ServiceUnavailable, """{"error":"maintenance","message":"Back at 18:00."}"""));
        Assert.Equal(1, changes);

        await state.ObserveAsync(Answer(HttpStatusCode.NoContent));
        Assert.Equal(PhoenixMaintenanceKind.None, state.Kind);
        Assert.Null(state.Message);
        Assert.Equal(2, changes);
    }

    [Fact]
    public async Task A_503_of_something_else_is_not_maintenance()
    {
        var state = new PhoenixMaintenance();
        await state.ObserveAsync(Answer(HttpStatusCode.ServiceUnavailable, "<html>Bad gateway</html>"));
        await state.ObserveAsync(Answer(HttpStatusCode.ServiceUnavailable, """{"error":"overloaded"}"""));
        Assert.Equal(PhoenixMaintenanceKind.None, state.Kind);
    }

    [Fact]
    public async Task The_header_says_only_the_website_is_closed()
    {
        var state = new PhoenixMaintenance();
        var answer = Answer(HttpStatusCode.NoContent);
        answer.Headers.Add(PhoenixMaintenance.Header, "website");
        answer.Headers.Add(PhoenixMaintenance.MessageHeader, "Moving%20to%20a%20new%20server.");

        await state.ObserveAsync(answer);
        Assert.Equal(PhoenixMaintenanceKind.Website, state.Kind);
        Assert.Equal("Moving to a new server.", state.Message);
    }
}
