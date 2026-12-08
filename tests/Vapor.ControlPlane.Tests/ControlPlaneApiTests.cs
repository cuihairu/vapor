using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.AspNetCore.Http.Json;
using Vapor.ControlPlane;
using Vapor.Protocol;
using Xunit;

namespace Vapor.ControlPlane.Tests;

public sealed class ControlPlaneApiTests
{
	[Fact]
	public async Task Healthz_ReturnsOk()
	{
		await using var factory = CreateFactory();
		using var client = factory.CreateClient();

		using HttpResponseMessage response = await client.GetAsync("/healthz");

		Assert.Equal(HttpStatusCode.OK, response.StatusCode);
	}

	[Fact]
	public async Task Metrics_ExposesTaskStatusAndAgentGauges()
	{
		await using TestFactory factory = CreateFactory();
		using var client = factory.CreateClient();

		// Seed the store fake so the gauge reflects a queued task.
		((FakeJobStore)factory.Services.GetRequiredService<IJobStore>()).QueuedTasks = 1;

		using HttpResponseMessage response = await client.GetAsync("/metrics");

		Assert.Equal(HttpStatusCode.OK, response.StatusCode);
		Assert.Contains("text/plain", response.Content.Headers.ContentType!.ToString());
		string body = await response.Content.ReadAsStringAsync();
		Assert.Contains("# TYPE vapor_controlplane_tasks_by_status gauge", body);
		Assert.Contains("vapor_controlplane_tasks_by_status{status=\"Queued\"} 1", body);
		Assert.Contains("vapor_controlplane_tasks_by_status{status=\"Running\"} 0", body);
		Assert.Contains("vapor_controlplane_agents_connected 0", body);
		Assert.Contains("vapor_controlplane_dispatch_failures_total{reason=\"no_capable_agent\"} 0", body);
		Assert.Contains("vapor_controlplane_dispatch_failures_total{reason=\"enqueue_failed\"} 0", body);
		Assert.Contains("vapor_controlplane_dispatch_failures_total{reason=\"attempts_exhausted\"} 0", body);
	}

	[Fact]
	public async Task AdminConfig_RequiresAuthorization()
	{
		await using var factory = CreateFactory();
		using var client = factory.CreateClient();

		using HttpResponseMessage response = await client.GetAsync("/v1/config");

		Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
	}

	[Fact]
	public async Task AdminConfig_ReturnsEmptyStateWithValidToken()
	{
		await using var factory = CreateFactory();
		using var client = factory.CreateClient();
		client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "admin-token");

		using HttpResponseMessage response = await client.GetAsync("/v1/config");

		Assert.Equal(HttpStatusCode.OK, response.StatusCode);
		string body = await response.Content.ReadAsStringAsync();
		using var doc = JsonDocument.Parse(body);
		Assert.True(doc.RootElement.TryGetProperty("global", out _));
		Assert.True(doc.RootElement.TryGetProperty("accounts", out _));
	}

	[Fact]
	public async Task SessionEvents_UpdateTrackerAndExposeSessionList()
	{
		await using TestFactory factory = CreateFactory();
		using var client = factory.CreateClient();
		client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "admin-token");

		using HttpResponseMessage post = await client.PostAsJsonAsync("/v1/sessions/events", new
		{
			accountName = "alice",
			eventType = "StateChanged",
			state = "ConnectingWait2FA",
			message = "need 2fa"
		});

		Assert.Equal(HttpStatusCode.OK, post.StatusCode);

		using HttpResponseMessage sessions = await client.GetAsync("/v1/sessions");
		Assert.Equal(HttpStatusCode.OK, sessions.StatusCode);
		string body = await sessions.Content.ReadAsStringAsync();
		using var doc = JsonDocument.Parse(body);
		Assert.Equal("alice", doc.RootElement.GetProperty("sessions")[0].GetProperty("accountName").GetString());
	}

	[Fact]
	public async Task SessionEvents_CreateAuthChallengeAndAllowSubmission()
	{
		await using TestFactory factory = CreateFactory();
		using var client = factory.CreateClient();
		client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "admin-token");

		using HttpResponseMessage post = await client.PostAsJsonAsync("/v1/sessions/events", new
		{
			accountName = "alice",
			eventType = "AuthCodeNeeded",
			state = "ConnectingWaitAuthCode",
			message = "enter code"
		});

		Assert.Equal(HttpStatusCode.OK, post.StatusCode);

		// Re-raise: the tracker's attempt generation must move to 2 and ride the
		// published SSE event.
		using HttpResponseMessage reRaise = await client.PostAsJsonAsync("/v1/sessions/events", new
		{
			accountName = "alice",
			eventType = "AuthCodeNeeded",
			state = "ConnectingWaitAuthCode",
			message = "enter code again"
		});
		Assert.Equal(HttpStatusCode.OK, reRaise.StatusCode);

		using HttpResponseMessage challenges = await client.GetAsync("/v1/auth/challenges");
		Assert.Equal(HttpStatusCode.OK, challenges.StatusCode);
		string challengeBody = await challenges.Content.ReadAsStringAsync();
		using var challengeDoc = JsonDocument.Parse(challengeBody);
		Assert.Equal(2, challengeDoc.RootElement.GetProperty("challenges")[0].GetProperty("attempt").GetInt32());

		using HttpResponseMessage submit = await client.PostAsJsonAsync("/v1/auth/challenges/alice/code", new
		{
			code = "123456",
			type = "2fa"
		});

		Assert.Equal(HttpStatusCode.OK, submit.StatusCode);
		Assert.Equal(3, factory.Events.AuthChallengeEvents.Count);
		Assert.Equal("auth_code_required", factory.Events.AuthChallengeEvents[0].ChallengeType);
		Assert.Equal(1, factory.Events.AuthChallengeEvents[0].Attempt);
		Assert.Equal("auth_code_required", factory.Events.AuthChallengeEvents[1].ChallengeType);
		Assert.Equal(2, factory.Events.AuthChallengeEvents[1].Attempt);
		Assert.Equal("code_provided_2fa", factory.Events.AuthChallengeEvents[2].ChallengeType);
		Assert.Equal("123456", factory.Events.AuthChallengeEvents[2].Code);
		Assert.Equal(1, factory.Events.AuthChallengeEvents[2].Attempt);
	}

	[Fact]
	public async Task SessionEvents_QrRequired_TracksChallengeWithQrTypeAndUrl()
	{
		await using TestFactory factory = CreateFactory();
		using var client = factory.CreateClient();
		client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "admin-token");

		using HttpResponseMessage post = await client.PostAsJsonAsync("/v1/sessions/events", new
		{
			accountName = "alice",
			eventType = "qr_required",
			state = "ConnectingWaitQr",
			message = "https://s.team/q/1/ABCDEF"
		});

		Assert.Equal(HttpStatusCode.OK, post.StatusCode);
		Assert.Equal("qr_required", Assert.Single(factory.Events.AuthChallengeEvents).ChallengeType);
		Assert.Equal("https://s.team/q/1/ABCDEF", factory.Events.AuthChallengeEvents[0].Message);
		Assert.Null(factory.Events.AuthChallengeEvents[0].Code);

		using HttpResponseMessage challenges = await client.GetAsync("/v1/auth/challenges");
		Assert.Equal(HttpStatusCode.OK, challenges.StatusCode);
		string body = await challenges.Content.ReadAsStringAsync();
		using var doc = JsonDocument.Parse(body);
		Assert.Equal("qr_required", doc.RootElement.GetProperty("challenges")[0].GetProperty("challengeType").GetString());

		// The QR challenge shows up in the session tracker too, with the challenge URL intact.
		using HttpResponseMessage sessions = await client.GetAsync("/v1/sessions?account=alice");
		string sessionsBody = await sessions.Content.ReadAsStringAsync();
		using var sessionsDoc = JsonDocument.Parse(sessionsBody);
		Assert.Equal("qr_required", sessionsDoc.RootElement.GetProperty("sessions")[0].GetProperty("eventType").GetString());
		Assert.Equal("https://s.team/q/1/ABCDEF", sessionsDoc.RootElement.GetProperty("sessions")[0].GetProperty("message").GetString());
	}

	[Fact]
	public async Task AuthChallengeEventsStream_AllowsAdminAndRedactsCodeProvidedPayload()
	{
		await using TestFactory factory = CreateFactory();
		using var client = factory.CreateClient();
		client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "admin-token");

		using var stream = await client.GetStreamAsync("/v1/auth/challenges/events?accountName=alice");
		using var reader = new StreamReader(stream, Encoding.UTF8);

		await factory.Events.WaitForAuthSubscriptionAsync();
		factory.Events.PublishAuthChallenge("alice", "code_provided_2fa", "Auth code provided for 2fa", "123456");

		Assert.Equal("event: ready", await reader.ReadLineAsync());
		Assert.Equal("data: {}", await reader.ReadLineAsync());
		Assert.True(string.IsNullOrEmpty(await reader.ReadLineAsync()));
		Assert.Equal("event: auth.code_provided_2fa", await reader.ReadLineAsync());
		string dataLine = await reader.ReadLineAsync() ?? string.Empty;
		Assert.Contains("\"challengeType\":\"code_provided_2fa\"", dataLine);
		Assert.DoesNotContain("\"code\"", dataLine);
	}

	[Fact]
	public async Task AuthChallengeEventsStream_AllowsAgentAndFiltersNonCodeProvidedEvents()
	{
		await using TestFactory factory = CreateFactory();
		AccountStore accounts = factory.Accounts;
		accounts.Upsert("alice", true, AccountDesiredState.Online, null, null, "agent-1", null, null);
		using var client = factory.CreateClient();
		client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "agent-token");

		using var stream = await client.GetStreamAsync("/v1/auth/challenges/events?accountName=alice");
		using var reader = new StreamReader(stream, Encoding.UTF8);

		await factory.Events.WaitForAuthSubscriptionAsync();
		factory.Events.PublishAuthChallenge("alice", "auth_code_required", "enter code");
		factory.Events.PublishAuthChallenge("alice", "code_provided_2fa", "Auth code provided for 2fa", "123456");

		Assert.Equal("event: ready", await reader.ReadLineAsync());
		Assert.Equal("data: {}", await reader.ReadLineAsync());
		Assert.True(string.IsNullOrEmpty(await reader.ReadLineAsync()));
		Assert.Equal("event: auth.code_provided_2fa", await reader.ReadLineAsync());
		string dataLine = await reader.ReadLineAsync() ?? string.Empty;
		Assert.Contains("\"challengeType\":\"code_provided_2fa\"", dataLine);
		Assert.Contains("\"code\":\"123456\"", dataLine);
	}

	[Fact]
	public async Task AuthChallengeEventsStream_RejectsAgentForAccountOwnedByAnotherAgent()
	{
		await using TestFactory factory = CreateFactory();
		AccountStore accounts = factory.Accounts;
		accounts.Upsert("alice", true, AccountDesiredState.Online, null, null, "agent-2", null, null);
		using var client = factory.CreateClient();
		client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "agent-token");

		using HttpResponseMessage response = await client.GetAsync("/v1/auth/challenges/events?accountName=alice");

		Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
	}

	[Fact]
	public async Task AuthChallengeEventsStream_TwoAgents_DeliversOnlyOwnedAccountCodes()
	{
		await using TestFactory factory = CreateFactory();
		AccountStore accounts = factory.Accounts;
		accounts.Upsert("alice", true, AccountDesiredState.Online, null, null, "agent-1", null, null);
		accounts.Upsert("bob", true, AccountDesiredState.Online, null, null, "agent-2", null, null);

		using var agentOneClient = factory.CreateClient();
		agentOneClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "agent-one-token");
		using var agentOneResponse = await agentOneClient.GetAsync(
			"/v1/auth/challenges/events?accountName=alice",
			HttpCompletionOption.ResponseHeadersRead);
		await using var agentOneStream = await agentOneResponse.Content.ReadAsStreamAsync();
		using var agentOneReader = new StreamReader(agentOneStream, Encoding.UTF8);

		using var agentTwoClient = factory.CreateClient();
		agentTwoClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "agent-two-token");
		using var agentTwoResponse = await agentTwoClient.GetAsync(
			"/v1/auth/challenges/events?accountName=bob",
			HttpCompletionOption.ResponseHeadersRead);
		await using var agentTwoStream = await agentTwoResponse.Content.ReadAsStreamAsync();
		using var agentTwoReader = new StreamReader(agentTwoStream, Encoding.UTF8);

		// Both streams must be registered before publishing: the endpoint
		// subscribes only after flushing the ready line, and a publish that
		// beats the second registration is dropped, leaving that reader
		// waiting on an event that never arrives.
		await factory.Events.WaitForAuthSubscriptionAsync(expectedSubscriptions: 2);

		// Bound every stream read so a stalled SSE body fails the test instead
		// of hanging the host until the Blame collector dumps it (12 min).
		using var readTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

		factory.Events.PublishAuthChallenge("alice", "code_provided_2fa", "agent one code", "111111");
		factory.Events.PublishAuthChallenge("bob", "code_provided_2fa", "agent two code", "222222");

		Assert.Equal("event: ready", await agentOneReader.ReadLineAsync(readTimeout.Token));
		Assert.Equal("data: {}", await agentOneReader.ReadLineAsync(readTimeout.Token));
		Assert.True(string.IsNullOrEmpty(await agentOneReader.ReadLineAsync(readTimeout.Token)));
		Assert.Equal("event: auth.code_provided_2fa", await agentOneReader.ReadLineAsync(readTimeout.Token));
		string one = await agentOneReader.ReadLineAsync(readTimeout.Token) ?? string.Empty;
		Assert.Contains("\"accountName\":\"alice\"", one);
		Assert.Contains("\"code\":\"111111\"", one);
		Assert.DoesNotContain("222222", one);

		Assert.Equal("event: ready", await agentTwoReader.ReadLineAsync(readTimeout.Token));
		Assert.Equal("data: {}", await agentTwoReader.ReadLineAsync(readTimeout.Token));
		Assert.True(string.IsNullOrEmpty(await agentTwoReader.ReadLineAsync(readTimeout.Token)));
		Assert.Equal("event: auth.code_provided_2fa", await agentTwoReader.ReadLineAsync(readTimeout.Token));
		string two = await agentTwoReader.ReadLineAsync(readTimeout.Token) ?? string.Empty;
		Assert.Contains("\"accountName\":\"bob\"", two);
		Assert.Contains("\"code\":\"222222\"", two);
		Assert.DoesNotContain("111111", two);
	}

	[Fact]
	public async Task AuthChallengeEventsStream_RejectsAgentWithoutAccountFilter()
	{
		await using TestFactory factory = CreateFactory();
		using var client = factory.CreateClient();
		client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "agent-token");

		using HttpResponseMessage response = await client.GetAsync("/v1/auth/challenges/events");

		Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
	}

	[Fact]
	public async Task AuthChallengeCodeSubmission_ReplaysStagedDeliveryWhenAgentReconnects()
	{
		await using TestFactory factory = CreateFactory();
		AccountStore accounts = factory.Accounts;
		accounts.Upsert("alice", true, AccountDesiredState.Online, null, null, "agent-1", null, null);
		accounts.Upsert("bob", true, AccountDesiredState.Online, null, null, "agent-2", null, null);

		using var adminClient = factory.CreateClient();
		adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "admin-token");
		using HttpResponseMessage submit = await adminClient.PostAsJsonAsync(
			"/v1/auth/challenges/alice/code",
			new { code = "123456", type = "2fa" });
		Assert.Equal(HttpStatusCode.OK, submit.StatusCode);
		// The live SSE event is published but no agent is subscribed: the staged
		// outbox entry is what survives for the reconnect replay (ARCH-09).
		Assert.Single(factory.Events.AuthChallengeEvents, e => e.ChallengeType.StartsWith("code_provided_", StringComparison.Ordinal));
		Assert.Equal(1, factory.Services.GetRequiredService<AuthChallengeOutbox>().Count);

		using var reconnectingAgentClient = factory.CreateClient();
		reconnectingAgentClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "agent-one-token");
		using var reconnectingAgentResponse = await reconnectingAgentClient.GetAsync(
			"/v1/auth/challenges/events?accountName=alice",
			HttpCompletionOption.ResponseHeadersRead);
		await using var reconnectingAgentStream = await reconnectingAgentResponse.Content.ReadAsStreamAsync();
		using var reconnectingAgentReader = new StreamReader(reconnectingAgentStream, Encoding.UTF8);

		// Bound stream reads so a stalled SSE body fails fast instead of
		// hanging the host until the Blame collector dumps it (12 min).
		using var readTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

		Assert.Equal("event: ready", await reconnectingAgentReader.ReadLineAsync(readTimeout.Token));
		Assert.Equal("data: {}", await reconnectingAgentReader.ReadLineAsync(readTimeout.Token));
		Assert.True(string.IsNullOrEmpty(await reconnectingAgentReader.ReadLineAsync(readTimeout.Token)));
		Assert.Equal("event: auth.code_provided_2fa", await reconnectingAgentReader.ReadLineAsync(readTimeout.Token));
		string replay = await reconnectingAgentReader.ReadLineAsync(readTimeout.Token) ?? string.Empty;
		Assert.Contains("\"accountName\":\"alice\"", replay);
		Assert.Contains("\"code\":\"123456\"", replay);

		using var otherAgentClient = factory.CreateClient();
		otherAgentClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "agent-two-token");
		using var otherAgentResponse = await otherAgentClient.GetAsync(
			"/v1/auth/challenges/events?accountName=alice",
			HttpCompletionOption.ResponseHeadersRead);
		Assert.Equal(HttpStatusCode.Forbidden, otherAgentResponse.StatusCode);

		// The endpoint writes the replay before it acknowledges the outbox entry
		// (at-least-once delivery: a stream that dies right after the write must be
		// able to receive the code again), so the replay line reaching this reader is
		// not proof that Acknowledge already ran. Poll the outbox with a bounded wait
		// instead of one immediate assertion (flake: CI 47980759091, 2026-12-08).
		AuthChallengeOutbox outbox = factory.Services.GetRequiredService<AuthChallengeOutbox>();
		DateTimeOffset acknowledgeDeadline = DateTimeOffset.UtcNow.AddSeconds(2);
		while (outbox.Count != 0 && DateTimeOffset.UtcNow < acknowledgeDeadline)
		{
			await Task.Delay(10);
		}
		Assert.Equal(0, outbox.Count);
	}

	private static TestFactory CreateFactory()
	{
		return new TestFactory();
	}

	[Fact]
	public async Task CreateScheduledJob_ReturnsTemplateWithNextRunAndRejectsInvalidSchedule()
	{
		using var store = new SqliteJobStore(":memory:");
		await using TestFactory factory = CreateFactory();
		factory.JobStore = store;
		using var client = factory.CreateClient();
		client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "admin-token");

		using HttpResponseMessage post = await client.PostAsJsonAsync("/v1/jobs", new
		{
			action = "ping",
			region = "us-east",
			targets = new[] { "alice" },
			payload = new { minutes = 30 },
			schedule = new { intervalSeconds = 300 }
		});

		Assert.Equal(HttpStatusCode.Accepted, post.StatusCode);
		string body = await post.Content.ReadAsStringAsync();
		using (var doc = JsonDocument.Parse(body))
		{
			JsonElement job = doc.RootElement.GetProperty("job");
			Assert.Equal("scheduled", job.GetProperty("status").GetString());
			Assert.Equal(300, job.GetProperty("schedule").GetProperty("intervalSeconds").GetInt32());
			Assert.True(job.TryGetProperty("nextRunAt", out JsonElement next) && next.ValueKind == JsonValueKind.String);
		}

		// Template has no tasks — nothing to dispatch until the schedule fires.
		string jobId = (await store.ListJobs(10, null, CancellationToken.None))[0].Id;
		JobWithTasks fetched = await store.GetJob(jobId, CancellationToken.None);
		Assert.Empty(fetched.Tasks);

		using HttpResponseMessage badPost = await client.PostAsJsonAsync("/v1/jobs", new
		{
			action = "ping",
			targets = new[] { "alice" },
			schedule = new { intervalSeconds = 0 }
		});

		Assert.Equal(HttpStatusCode.BadRequest, badPost.StatusCode);
		string badBody = await badPost.Content.ReadAsStringAsync();
		Assert.Contains("intervalSeconds", badBody);
	}

	[Fact]
	public async Task CreateJobApi_DoesNotPersistCredentialPayload()
	{
		using var store = new SqliteJobStore(":memory:");
		await using TestFactory factory = CreateFactory();
		factory.JobStore = store;
		using var client = factory.CreateClient();
		client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "admin-token");

		using HttpResponseMessage response = await client.PostAsJsonAsync("/v1/jobs", new
		{
			action = "login",
			targets = new[] { "alice" },
			payload = new Dictionary<string, object?>
			{
				["password"] = "api-secret",
				["refreshToken"] = "api-refresh",
				["message"] = "keep",
			},
		});

		Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
		JobWithTasks created = await store.GetJob(
			(await store.ListJobs(1, null, CancellationToken.None)).Single().Id,
			CancellationToken.None);

		JobTask task = Assert.Single(created.Tasks);
		Assert.False(task.Payload!.ContainsKey("password"));
		Assert.False(task.Payload.ContainsKey("refreshToken"));
		Assert.Equal("keep", task.Payload["message"]?.ToString());
	}

	[Fact]
	public async Task PurgeSecretPayloads_ApiNoLongerReturnsHistoricalCredentials()
	{
		using var store = new SqliteJobStore(":memory:");
		await using TestFactory factory = CreateFactory();
		factory.JobStore = store;
		using var client = factory.CreateClient();
		client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "admin-token");

		// A synthetic pre-ARCH-01 job/task row holding plaintext credentials.
		RawJobStoreExec(store, "INSERT INTO jobs (id, action, region, targets_json, meta_json, status, created_at_ms, updated_at_ms, payload_json) VALUES ($id, 'login', '', '[\"alice\"]', '{}', 'Finished', 1, 1, $payload)",
			("$id", "job-old"), ("$payload", """{"password":"old-pass","refreshToken":"old-refresh"}"""));
		RawJobStoreExec(store, "INSERT INTO tasks (id, job_id, target, action, region, payload_json, status, attempt, created_at_ms, updated_at_ms) VALUES ($id, 'job-old', 'alice', 'login', '', $payload, 'Finished', 0, 1, 1)",
			("$id", "task-old"), ("$payload", """{"access_token":"old-access","two_factor_code":"old-code","message":"keep"}"""));

		// The historical secret in the task payload is visible through the API before the scrub.
		using HttpResponseMessage before = await client.GetAsync("/v1/jobs/job-old");
		Assert.Equal(HttpStatusCode.OK, before.StatusCode);
		string beforeBody = await before.Content.ReadAsStringAsync();
		Assert.Contains("old-access", beforeBody, StringComparison.Ordinal);
		Assert.Contains("old-code", beforeBody, StringComparison.Ordinal);

		(int jobs, int tasks) = await store.PurgeSecretPayloadsAsync(dryRun: false, backupPath: null, CancellationToken.None);
		Assert.Equal(1, jobs);
		Assert.Equal(1, tasks);

		// After the scrub the API projection no longer exposes the old credentials.
		using HttpResponseMessage after = await client.GetAsync("/v1/jobs/job-old");
		Assert.Equal(HttpStatusCode.OK, after.StatusCode);
		string afterBody = await after.Content.ReadAsStringAsync();
		Assert.DoesNotContain("old-access", afterBody, StringComparison.Ordinal);
		Assert.DoesNotContain("old-code", afterBody, StringComparison.Ordinal);
		Assert.Contains("keep", afterBody, StringComparison.Ordinal);
	}

	[Fact]
	public async Task PurgeSecretPayloads_EndpointRequiresConfirmForDestructiveScrub()
	{
		using var store = new SqliteJobStore(":memory:");
		await using TestFactory factory = CreateFactory();
		factory.JobStore = store;
		using var client = factory.CreateClient();
		client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "admin-token");

		// dryRun=false without confirm must be rejected.
		using HttpResponseMessage rejected = await client.PostAsJsonAsync("/v1/jobs/secret-payloads/purge", new { dryRun = false });
		Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
		Assert.Contains("confirm", await rejected.Content.ReadAsStringAsync(), StringComparison.Ordinal);

		// Explicit false must take the same guarded path as an omitted confirm.
		using HttpResponseMessage explicitlyRejected = await client.PostAsJsonAsync(
			"/v1/jobs/secret-payloads/purge",
			new { dryRun = false, confirm = false });
		Assert.Equal(HttpStatusCode.BadRequest, explicitlyRejected.StatusCode);

		// dryRun=true (default) returns a preview without writing.
		using HttpResponseMessage preview = await client.PostAsJsonAsync("/v1/jobs/secret-payloads/purge", new { });
		Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
		string previewBody = await preview.Content.ReadAsStringAsync();
		Assert.Contains("dryRun", previewBody, StringComparison.Ordinal);
		Assert.Contains("jobs", previewBody, StringComparison.Ordinal);
	}

	[Fact]
	public async Task PurgeSecretPayloads_EndpointScrubsWhenConfirmed()
	{
		using var store = new SqliteJobStore(":memory:");
		await using TestFactory factory = CreateFactory();
		factory.JobStore = store;
		using var client = factory.CreateClient();
		client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "admin-token");

		RawJobStoreExec(store, "INSERT INTO jobs (id, action, region, targets_json, meta_json, status, created_at_ms, updated_at_ms, payload_json) VALUES ($id, 'login', '', '[\"alice\"]', '{}', 'Finished', 1, 1, '{}')",
			("$id", "job-old"));
		RawJobStoreExec(store, "INSERT INTO tasks (id, job_id, target, action, region, payload_json, status, attempt, created_at_ms, updated_at_ms) VALUES ($id, 'job-old', 'alice', 'login', '', $payload, 'Finished', 0, 1, 1)",
			("$id", "task-old"), ("$payload", """{"password":"endpoint-secret","message":"keep"}"""));

		using HttpResponseMessage scrub = await client.PostAsJsonAsync("/v1/jobs/secret-payloads/purge", new { dryRun = false, confirm = true });
		Assert.Equal(HttpStatusCode.OK, scrub.StatusCode);
		string scrubBody = await scrub.Content.ReadAsStringAsync();
		Assert.Contains("\"tasks\":1", scrubBody, StringComparison.Ordinal);

		using HttpResponseMessage after = await client.GetAsync("/v1/jobs/job-old");
		Assert.Equal(HttpStatusCode.OK, after.StatusCode);
		string afterBody = await after.Content.ReadAsStringAsync();
		Assert.DoesNotContain("endpoint-secret", afterBody, StringComparison.Ordinal);
		Assert.Contains("keep", afterBody, StringComparison.Ordinal);
	}

	[Fact]
	public async Task PurgeSecretPayloads_RollsBackJobScrubWhenTaskScrubFails()
	{
		using var store = new SqliteJobStore(":memory:");
		RawJobStoreExec(store, "INSERT INTO jobs (id, action, region, targets_json, meta_json, status, created_at_ms, updated_at_ms, payload_json) VALUES ($id, 'login', '', '[\"alice\"]', '{}', 'Finished', 1, 1, $payload)",
			("$id", "job-old"), ("$payload", """{"password":"job-secret"}"""));
		RawJobStoreExec(store, "INSERT INTO tasks (id, job_id, target, action, region, payload_json, status, attempt, created_at_ms, updated_at_ms) VALUES ($id, 'job-old', 'alice', 'login', '', $payload, 'Finished', 0, 1, 1)",
			("$id", "task-old"), ("$payload", """{"password":"task-secret"}"""));
		RawJobStoreExec(store, "CREATE TRIGGER reject_task_scrub BEFORE UPDATE ON tasks WHEN NEW.id = 'task-old' BEGIN SELECT RAISE(ABORT, 'forced task scrub failure'); END;");

		await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() =>
			store.PurgeSecretPayloadsAsync(dryRun: false, backupPath: null, CancellationToken.None));

		string jobPayload = RawJobStoreScalar(store, "SELECT payload_json FROM jobs WHERE id = 'job-old'");
		string taskPayload = RawJobStoreScalar(store, "SELECT payload_json FROM tasks WHERE id = 'task-old'");
		Assert.Contains("job-secret", jobPayload, StringComparison.Ordinal);
		Assert.Contains("task-secret", taskPayload, StringComparison.Ordinal);
	}

	[Fact]
	public async Task PurgeSecretPayloads_EndpointRejectsBackupPathEqualToLiveDatabase()
	{
		string databasePath = Path.Combine(Path.GetTempFileName());
		using var store = new SqliteJobStore(databasePath);
		await using TestFactory factory = CreateFactory();
		factory.JobStore = store;
		using var client = factory.CreateClient();
		client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "admin-token");

		using HttpResponseMessage response = await client.PostAsJsonAsync("/v1/jobs/secret-payloads/purge", new
		{
			dryRun = false,
			confirm = true,
			backupPath = databasePath,
		});

		Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
		Assert.Contains("must differ", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
	}

	private static void RawJobStoreExec(SqliteJobStore store, string sql, params (string Name, object Value)[] parameters)
	{
		var connectionField = typeof(SqliteJobStore).GetField("_connection", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
		Assert.NotNull(connectionField);
		var connection = (Microsoft.Data.Sqlite.SqliteConnection?)connectionField!.GetValue(store);
		Assert.NotNull(connection);

		using var cmd = connection!.CreateCommand();
		cmd.CommandText = sql;
		foreach ((string name, object value) in parameters)
		{
			cmd.Parameters.AddWithValue(name, value);
		}
		cmd.ExecuteNonQuery();
	}

	private static string RawJobStoreScalar(SqliteJobStore store, string sql)
	{
		var connectionField = typeof(SqliteJobStore).GetField("_connection", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
		Assert.NotNull(connectionField);
		var connection = (Microsoft.Data.Sqlite.SqliteConnection?)connectionField!.GetValue(store);
		Assert.NotNull(connection);

		using var cmd = connection!.CreateCommand();
		cmd.CommandText = sql;
		return (string)cmd.ExecuteScalar()!;
	}

	[Theory]
	[InlineData("/v1/jobs")]
	[InlineData("/v1/accounts/alice/loot")]
	[InlineData("/v1/auth/challenges/alice/code")]
	public async Task WriteEndpoints_WithMalformedJsonBody_Return400Not500(string path)
	{
		// Syntactically broken JSON must be rejected by model binding as a 400
		// before any handler logic runs — never surface as a 500. (Semantic
		// validation 400s are covered elsewhere; this pins the parse layer.)
		await using var factory = CreateFactory();
		using var client = factory.CreateClient();
		client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "admin-token");

		using var content = new StringContent("{\"action\": ", Encoding.UTF8, "application/json");
		using HttpResponseMessage response = await client.PostAsync(path, content);

		Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
	}

	// Internal so the performance benchmarks can spin up the same API host.
	internal sealed class TestFactory : WebApplicationFactory<Program>
	{
		public RecordingEventBroker Events { get; } = new();

		/// <summary>Optional store override; a stub is used when unset.</summary>
		public IJobStore? JobStore { get; set; }

		/// <summary>Optional webhook delivery-log override; an in-memory store is used when unset.</summary>
		public IWebhookDeliveryStore? WebhookDeliveryStore { get; set; }

		public AccountStore Accounts { get; } = new();

		protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
		{
			builder.UseEnvironment("Development");
			builder.ConfigureServices(services =>
			{
				services.RemoveAll<IJobStore>();
				services.RemoveAll<IEventBroker>();
				services.RemoveAll<SessionTracker>();
				services.RemoveAll<AuthChallengeTracker>();
				services.RemoveAll<IWebhookDeliveryStore>();
				services.RemoveAll<AccountStore>();
				services.AddSingleton(new Config(
					"admin-token",
					new Dictionary<string, DateTimeOffset?>
					{
						["agent-token"] = null,
						["agent-one-token"] = null,
						["agent-two-token"] = null
					},
					"Data Source=:memory:",
					300,
					false,
					":memory:",
					CrawlDbPath: ":memory:",
					ConfigDbPath: ":memory:",
					AgentKeyAgentIds: new Dictionary<string, string>
					{
						["agent-token"] = "agent-1",
						["agent-one-token"] = "agent-1",
						["agent-two-token"] = "agent-2"
					}));
				services.AddSingleton<IJobStore>(JobStore ?? new FakeJobStore());
				services.AddSingleton<IEventBroker>(Events);
				services.AddSingleton<SessionTracker>();
				services.AddSingleton<AuthChallengeTracker>();
				services.AddSingleton<IWebhookDeliveryStore>(WebhookDeliveryStore ?? new SqliteWebhookDeliveryStore(":memory:"));
				services.AddSingleton(Accounts);
			});
		}
	}

	private sealed class FakeJobStore : IJobStore
	{
		/// <summary>Queued count served by <see cref="GetTaskStatusCounts"/> (for the /metrics test).</summary>
		public int QueuedTasks { get; set; }

		public Task<JobWithTasks> CreateJob(CreateJobRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
		public Task<JobWithTasks> GetJob(string jobId, CancellationToken cancellationToken) => throw new NotSupportedException();
		public Task<IReadOnlyList<Job>> ListJobs(int limit, string? account, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Job>>([]);
		public Task<IReadOnlyList<JobTask>> ListRecentTasksForTarget(string target, int limit, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<JobTask>>([]);
		public Task<IReadOnlyList<TaskCancel>> CancelJob(string jobId, CancellationToken cancellationToken) => throw new NotSupportedException();
		public Task<IReadOnlyDictionary<Vapor.Protocol.JobTaskStatus, int>> GetTaskStatusCounts(CancellationToken cancellationToken) =>
			Task.FromResult<IReadOnlyDictionary<Vapor.Protocol.JobTaskStatus, int>>(
				new Dictionary<Vapor.Protocol.JobTaskStatus, int> { [Vapor.Protocol.JobTaskStatus.Queued] = QueuedTasks });
		public Task<IReadOnlyList<Job>> ListDueScheduledJobs(DateTimeOffset now, int limit, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Job>>([]);
		public Task<bool> HasActiveChildJob(string templateJobId, CancellationToken cancellationToken) => Task.FromResult(false);
		public Task<Job?> TriggerScheduledJob(string templateJobId, DateTimeOffset nextRunAt, IReadOnlyDictionary<string, string>? extraMeta, CancellationToken cancellationToken) => Task.FromResult<Job?>(null);
		public Task<bool> AdvanceSchedule(string templateJobId, DateTimeOffset nextRunAt, CancellationToken cancellationToken) => Task.FromResult(false);
		public Task<JobTask?> ClaimNextQueuedTask(string region, CancellationToken cancellationToken) => Task.FromResult<JobTask?>(null);
		public Task RequeueTask(string taskId, TimeSpan? retryDelay, CancellationToken cancellationToken) => Task.CompletedTask;
		public Task<int> RequeueStaleRunningTasks(TimeSpan taskLease, CancellationToken cancellationToken) => Task.FromResult(0);
		public Task MarkTaskClaimedBy(string taskId, int attempt, string agentId, CancellationToken cancellationToken) => Task.CompletedTask;
		public Task<Dictionary<string, int>> CountRunningTasksByAgent(CancellationToken cancellationToken) => Task.FromResult(new Dictionary<string, int>());
		public Task<bool> HeartbeatTask(string taskId, int attempt, CancellationToken cancellationToken) => throw new NotSupportedException();
		public Task<(JobTask Task, Job Job)> SetTaskResult(TaskResult result, CancellationToken cancellationToken) => throw new NotSupportedException();
		public Task<(JobTask Task, Job Job)> FailRunningTask(string taskId, string error, CancellationToken cancellationToken) => throw new NotSupportedException();
		public Task<(int Jobs, int Tasks)> PurgeSecretPayloadsAsync(bool dryRun, string? backupPath, CancellationToken cancellationToken) => Task.FromResult((0, 0));
	}

	internal sealed class RecordingEventBroker : IEventBroker
	{
		private readonly object _gate = new();
		private readonly List<AuthSubscription> _authSubscriptions = [];
		private readonly List<JobSubscription> _jobSubscriptions = [];

		public List<Event> Events { get; } = [];
		public List<AuthChallengeEvent> AuthChallengeEvents { get; } = [];
		// Subscription-readiness waiters. The SSE endpoint registers its broker
		// subscription AFTER flushing the ready line, so a test that opens two
		// streams must wait for both registrations — completing on the first one
		// let PublishAuthChallenge race the second registration and drop the
		// event, leaving that reader stuck in ReadLineAsync forever (CI macos
		// Debug hang, Blame dump run 43150002841).
		private readonly List<(int Expected, TaskCompletionSource Waiter)> _authSubscriptionWaits = [];

		/// <summary>Active job-event subscriptions (mirrors <see cref="EventBroker"/> semantics; used by benchmarks).</summary>
		public int ActiveJobSubscriptions
		{
			get { lock (_gate) { return _jobSubscriptions.Count; } }
		}

		public void Publish(string? jobId, string type, IReadOnlyDictionary<string, object?>? payload)
		{
			var evt = new Event(Guid.NewGuid().ToString("N"), jobId, type, DateTimeOffset.UtcNow, payload);
			Events.Add(evt);

			// Mirror the real broker: exact-jobId subscribers plus "*" global ones.
			List<ChannelWriter<Event>> writers;
			lock (_gate)
			{
				writers = _jobSubscriptions
					.Where(sub => sub.JobId == "*" || string.Equals(sub.JobId, jobId, StringComparison.Ordinal))
					.Select(sub => sub.Channel.Writer)
					.ToList();
			}

			foreach (var writer in writers)
			{
				_ = writer.TryWrite(evt);
			}
		}

		public void PublishSession(string accountName, string eventType, string state, string? message = null)
		{
			Events.Add(new Event(Guid.NewGuid().ToString("N"), null, $"session.{eventType}", DateTimeOffset.UtcNow, new Dictionary<string, object?>
			{
				["accountName"] = accountName,
				["state"] = state,
				["message"] = message
			}));
		}

		public void PublishAuthChallenge(string accountName, string challengeType, string? message = null, string? code = null, int attempt = 1)
		{
			var evt = new AuthChallengeEvent(Guid.NewGuid().ToString("N"), accountName, challengeType, message, code, DateTimeOffset.UtcNow, null, attempt);
			AuthChallengeEvents.Add(evt);

			List<ChannelWriter<AuthChallengeEvent>> writers;
			lock (_gate)
			{
				writers = _authSubscriptions
					.Where(sub => sub.AccountName == null || string.Equals(sub.AccountName, accountName, StringComparison.OrdinalIgnoreCase))
					.Select(sub => sub.Channel.Writer)
					.ToList();
			}

			foreach (var writer in writers)
			{
				_ = writer.TryWrite(evt);
			}
		}

		public async IAsyncEnumerable<Event> Subscribe([EnumeratorCancellation] CancellationToken cancellationToken, string jobId)
		{
			var channel = Channel.CreateUnbounded<Event>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
			var subscription = new JobSubscription(channel, jobId);

			lock (_gate)
			{
				_jobSubscriptions.Add(subscription);
			}

			try
			{
				await foreach (var evt in channel.Reader.ReadAllAsync(cancellationToken))
				{
					yield return evt;
				}
			}
			finally
			{
				lock (_gate)
				{
					_jobSubscriptions.Remove(subscription);
				}
				channel.Writer.TryComplete();
			}
		}

		public IAsyncEnumerable<SessionEvent> SubscribeSessions(CancellationToken cancellationToken, string? accountName = null) => Empty<SessionEvent>();
		public async IAsyncEnumerable<AuthChallengeEvent> SubscribeAuthChallenges([EnumeratorCancellation] CancellationToken cancellationToken, string? accountName = null)
		{
			var channel = Channel.CreateUnbounded<AuthChallengeEvent>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
			var subscription = new AuthSubscription(channel, accountName);

			lock (_gate)
			{
				_authSubscriptions.Add(subscription);
				for (int i = _authSubscriptionWaits.Count - 1; i >= 0; i--)
				{
					if (_authSubscriptions.Count >= _authSubscriptionWaits[i].Expected)
					{
						_authSubscriptionWaits[i].Waiter.TrySetResult();
						_authSubscriptionWaits.RemoveAt(i);
					}
				}
			}

			try
			{
				await foreach (var evt in channel.Reader.ReadAllAsync(cancellationToken))
				{
					yield return evt;
				}
			}
			finally
			{
				lock (_gate)
				{
					_authSubscriptions.Remove(subscription);
				}
				channel.Writer.TryComplete();
			}
		}

		/// <summary>Resolves once at least <paramref name="expectedSubscriptions"/> auth-challenge SSE streams have registered with the broker.</summary>
		public Task WaitForAuthSubscriptionAsync(int expectedSubscriptions = 1)
		{
			lock (_gate)
			{
				if (_authSubscriptions.Count >= expectedSubscriptions)
				{
					return Task.CompletedTask;
				}

				var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
				_authSubscriptionWaits.Add((expectedSubscriptions, waiter));
				return waiter.Task;
			}
		}

		private static async IAsyncEnumerable<T> Empty<T>()
		{
			await Task.CompletedTask;
			yield break;
		}

		private sealed record AuthSubscription(Channel<AuthChallengeEvent> Channel, string? AccountName);
		private sealed record JobSubscription(Channel<Event> Channel, string JobId);
	}
}
