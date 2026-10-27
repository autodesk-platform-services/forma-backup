using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using FormaBackup.ApiClient.Entities;
using FluentAssertions;
using Xunit;

namespace FormaBackup.ApiClient.UnitTests;

public class AuthenticationSafetyTests
{
    private const string AccountId = "7c38872a-5127-4a95-b9ee-4014256e29ad";

    [Fact]
    public async Task ConcurrentRequests_Should_Share_One_AccessTokenRefresh()
    {
        var authenticationCalls = 0;
        var apiCalls = 0;
        var bearerTokens = new ConcurrentBag<string?>();
        var handler = new StubHandler(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref authenticationCalls);
                return Response(request, HttpStatusCode.OK,
                    "{\"access_token\":\"shared-test-token\",\"expires_in\":3600}");
            }

            Interlocked.Increment(ref apiCalls);
            bearerTokens.Add(request.Headers.Authorization?.Parameter);
            return Response(request, HttpStatusCode.OK, "{\"links\":{},\"data\":[]}");
        });
        var client = CreateClient(handler);

        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => client.GetProjects()));

        authenticationCalls.Should().Be(1);
        apiCalls.Should().Be(20);
        bearerTokens.Should().OnlyContain(token => token == "shared-test-token");
        client.Config.HttpClient.DefaultRequestHeaders.Authorization.Should().BeNull();
    }

    [Fact]
    public async Task ProtectedRequest_401_Should_Refresh_And_Replay_Once()
    {
        var authenticationCalls = 0;
        var apiCalls = 0;
        var bearerTokens = new ConcurrentQueue<string?>();
        var handler = new StubHandler(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                var tokenNumber = Interlocked.Increment(ref authenticationCalls);
                return Response(request, HttpStatusCode.OK,
                    $"{{\"access_token\":\"test-token-{tokenNumber}\",\"expires_in\":3600}}");
            }

            bearerTokens.Enqueue(request.Headers.Authorization?.Parameter);
            return Interlocked.Increment(ref apiCalls) == 1
                ? Response(request, HttpStatusCode.Unauthorized, "rejected-token-response")
                : Response(request, HttpStatusCode.OK, "{\"links\":{},\"data\":[]}");
        });
        var client = CreateClient(handler);

        var projects = await client.GetProjects();

        projects.Should().BeEmpty();
        authenticationCalls.Should().Be(2);
        apiCalls.Should().Be(2);
        bearerTokens.Should().ContainInOrder("test-token-1", "test-token-2");
    }

    [Fact]
    public async Task ForbiddenProject_Response_Should_Not_Discard_A_Valid_Shared_Token()
    {
        var authenticationCalls = 0;
        var apiCalls = 0;
        var client = CreateClient(new StubHandler(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref authenticationCalls);
                return Response(request, HttpStatusCode.OK, "{\"access_token\":\"valid-token\",\"expires_in\":3600}");
            }
            return Interlocked.Increment(ref apiCalls) == 1
                ? Response(request, HttpStatusCode.Forbidden, "permission denied")
                : Response(request, HttpStatusCode.OK, "{\"links\":{},\"data\":[]}");
        }));
        Func<Task> denied = () => client.GetProjects();
        await denied.Should().ThrowAsync<HttpRequestException>();
        (await client.GetProjects()).Should().BeEmpty();
        authenticationCalls.Should().Be(1);
    }

    [Fact]
    public async Task ConcurrentRejectedRequests_Should_Refresh_Only_The_Rejected_Generation()
    {
        const int concurrent = 12;
        var authenticationCalls = 0;
        var rejectedCalls = 0;
        var releaseRejectedRequests = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = CreateClient(new AsyncHandler(async request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                var number = Interlocked.Increment(ref authenticationCalls);
                return Response(request, HttpStatusCode.OK, $"{{\"access_token\":\"token-{number}\",\"expires_in\":3600}}");
            }
            if (request.Headers.Authorization?.Parameter == "token-1")
            {
                if (Interlocked.Increment(ref rejectedCalls) == concurrent) releaseRejectedRequests.SetResult();
                await releaseRejectedRequests.Task.WaitAsync(TimeSpan.FromSeconds(10));
                return Response(request, HttpStatusCode.Unauthorized, "expired");
            }
            return Response(request, HttpStatusCode.OK, "{\"links\":{},\"data\":[]}");
        }));
        await Task.WhenAll(Enumerable.Range(0, concurrent).Select(_ => client.GetProjects()));
        authenticationCalls.Should().Be(2);
        rejectedCalls.Should().Be(concurrent);
    }

    [Fact]
    public async Task Pagination_Should_Reject_Foreign_Bearer_Destination()
    {
        var requests = 0;
        var handler = new StubHandler(request =>
        {
            Interlocked.Increment(ref requests);
            return request.Method == HttpMethod.Post
                ? Response(request, HttpStatusCode.OK,
                    "{\"access_token\":\"test-token\",\"expires_in\":3600}")
                : Response(request, HttpStatusCode.OK,
                    "{\"links\":{\"next\":{\"href\":\"https://example.invalid/steal\"}},\"data\":[]}");
        });
        var client = CreateClient(handler);

        Func<Task> act = () => client.GetProjects();

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*restricted*");
        requests.Should().Be(2);
    }

    [Fact]
    public async Task MalformedAuthenticationPayload_Should_Fail_Without_Echoing_Body()
    {
        const string sentinel = "SENSITIVE_RESPONSE_SENTINEL";
        var handler = new StubHandler(request => Response(
            request,
            HttpStatusCode.OK,
            $"{{\"unexpected\":\"{sentinel}\"}}"));
        var client = CreateClient(handler);

        Func<Task> act = () => client.GetProjects();

        var exception = await act.Should().ThrowAsync<InvalidDataException>();
        exception.Which.Message.Should().NotContain(sentinel);
    }

    [Fact]
    public async Task MalformedProjectsPayload_Should_Fail_Deterministically()
    {
        var handler = new StubHandler(request => request.Method == HttpMethod.Post
            ? Response(request, HttpStatusCode.OK,
                "{\"access_token\":\"test-token\",\"expires_in\":3600}")
            : Response(request, HttpStatusCode.OK, "null"));
        var client = CreateClient(handler);

        Func<Task> act = () => client.GetProjects();

        await act.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*project list*");
    }

    [Fact]
    public async Task FolderItem_WithoutIncludedTipVersion_Should_Fail_InsteadOf_SilentlySkippingFile()
    {
        const string projectId = "b.7468066c-53e6-4acf-8086-6b5fce0048d6";
        const string folderId = "urn:adsk.wipprod:fs.folder:co.unit-test";
        var handler = new StubHandler(request => request.Method == HttpMethod.Post
            ? Response(request, HttpStatusCode.OK,
                "{\"access_token\":\"test-token\",\"expires_in\":3600}")
            : Response(request, HttpStatusCode.OK,
                "{\"data\":[{\"type\":\"items\",\"id\":\"urn:item\",\"relationships\":{\"tip\":{\"data\":{\"type\":\"versions\",\"id\":\"urn:missing-version\"}}}}],\"included\":[]}"));
        var client = CreateClient(handler);
        var folder = new Folder(client)
        {
            ProjectId = projectId,
            FolderId = folderId,
            Name = "Project Files"
        };

        Func<Task> act = () => client.GetFolderContents(folder);

        await act.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*downloadable current version*");
        folder.Files.Should().BeEmpty();
        folder.Subfolders.Should().BeEmpty();
    }

    private static ApiClient CreateClient(HttpMessageHandler handler)
    {
        return TwoLeggedApiClient.Configure()
            .WithClientId("unit-test-client")
            .AndClientSecret("unit-test-secret")
            .ForAccount(AccountId)
            .WithOptions(options =>
            {
                options.HttpClient = new HttpClient(handler);
                options.RetryAttempts = 0;
                options.InitialRetryInSeconds = 0;
            })
            .Create();
    }

    private static HttpResponseMessage Response(
        HttpRequestMessage request,
        HttpStatusCode status,
        string body)
    {
        return new HttpResponseMessage(status)
        {
            RequestMessage = request,
            Content = new StringContent(body)
        };
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responseFactory;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory)
        {
            _responseFactory = responseFactory;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(_responseFactory(request));
        }
    }

    private sealed class AsyncHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _respond;
        public AsyncHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) => _respond = respond;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => _respond(request);
    }
}
