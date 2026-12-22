using FluentAssertions;
using NUnit.Framework;
using Resgrid.Providers.ApiClient.V4;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Audio.Tests
{
	[TestFixture]
	public sealed class RelayReleaseCheckTests
	{
		[Test]
		public void SafeDestinationAllowsApprovedReleaseAndResgridOriginsOnly()
		{
			RelayReleaseCheck.SafeDestination("https://github.com/Resgrid/Relay/releases/tag/v2026.12.4").Should().BeTrue();
			RelayReleaseCheck.SafeDestination("https://resgrid.com/changelog?product=relay").Should().BeTrue();
			RelayReleaseCheck.SafeDestination("https://app.resgrid.com/User/Help/ReleaseHistory").Should().BeTrue();
			RelayReleaseCheck.SafeDestination("https://dispatch.example.gov/User/Help/ReleaseHistory", "https://dispatch.example.gov").Should().BeTrue();

			RelayReleaseCheck.SafeDestination("https://github.com/OtherOrg/Relay/releases/tag/v1").Should().BeFalse();
			RelayReleaseCheck.SafeDestination("https://evil.example/download").Should().BeFalse();
			RelayReleaseCheck.SafeDestination("http://resgrid.com/changelog").Should().BeFalse();
			RelayReleaseCheck.SafeDestination("https://user:pass@resgrid.com/changelog").Should().BeFalse();
			RelayReleaseCheck.SafeDestination(null).Should().BeFalse();
		}

		[Test]
		public async Task CheckAsyncSendsRelayClientHeadersAndParsesStandardEnvelope()
		{
			var handler = new RecordingHandler(req =>
			{
				if (req.RequestUri.AbsolutePath.Contains("ReleaseNotes/GetRelayUpdate"))
				{
					return Json(HttpStatusCode.OK, """
					{
					  "Status": "success",
					  "Data": {
					    "Version": "2026.12.5",
					    "Destination": "https://github.com/Resgrid/Relay/releases/tag/v2026.12.5",
					    "Delivery": "native",
					    "Security": true
					  }
					}
					""");
				}
				return Json(HttpStatusCode.NotFound, "{}");
			});

			var options = new ResgridApiClientOptions
			{
				BaseUrl = "https://api.resgrid.test",
				ClientId = "relay-test",
				ClientSecret = "secret",
				GrantType = ResgridAuthGrantType.SystemApiKey,
				SystemApiKey = "test-key",
				DepartmentId = "42"
			};

			var update = await RelayReleaseCheck.CheckAsync(options, CancellationToken.None, handler, installedVersionOverride: "2026.12.2");
			update.Should().NotBeNull();
			update.Version.Should().Be("2026.12.5");
			update.Security.Should().BeTrue();

			var req = handler.Requests.Should().ContainSingle().Subject;
			req.Headers.GetValues("X-Resgrid-Client").Should().Contain("relay");
			req.Headers.Contains("X-Resgrid-App-Version").Should().BeTrue();
			req.Headers.UserAgent.ToString().Should().Contain("ResgridRelay/");
			req.RequestUri.Query.Should().Contain("installedVersion=2026.12.2").And.Contain("departmentId=42");
		}

		[Test]
		public async Task CheckWhatsNewAsyncParsesReleasesAndTolerates404FromOlderServers()
		{
			var okHandler = new RecordingHandler(_ => Json(HttpStatusCode.OK, """
			{
			  "Status": "success",
			  "Data": {
			    "UpdateAvailable": { "Version": "2026.12.5", "Destination": "https://github.com/Resgrid/Relay/releases/tag/v2026.12.5", "Delivery": "native", "Security": false },
			    "Releases": [
			      {
			        "Version": "2026.12.4",
			        "Title": "Relay 2026.12.4",
			        "SummaryText": "Improved LiveKit reconnect.",
			        "PublishedOn": "2026-12-10T00:00:00Z",
			        "Security": false,
			        "Items": [{ "Key": "k1", "Category": "Fixed", "Title": "Audio reconnect", "BodyText": "Handles brief dropouts." }]
			      }
			    ]
			  }
			}
			"""));

			var options = new ResgridApiClientOptions
			{
				BaseUrl = "https://api.resgrid.test",
				ClientId = "relay-test",
				ClientSecret = "secret",
				GrantType = ResgridAuthGrantType.SystemApiKey,
				SystemApiKey = "test-key",
				DepartmentId = "42"
			};

			var payload = await RelayReleaseCheck.CheckWhatsNewAsync(options, "2026.12.2", CancellationToken.None, okHandler, installedVersionOverride: "2026.12.4");
			payload.Should().NotBeNull();
			payload.UpdateAvailable.Version.Should().Be("2026.12.5");
			payload.Releases.Should().ContainSingle(r => r.Version == "2026.12.4" && r.Items.Length == 1);
			okHandler.Requests.Single().RequestUri.Query.Should().Contain("sinceVersion=2026.12.2");

			var olderServerHandler = new RecordingHandler(_ => Json(HttpStatusCode.NotFound, "{}"));
			var unsupported = await RelayReleaseCheck.CheckWhatsNewAsync(options, "2026.12.2", CancellationToken.None, olderServerHandler, installedVersionOverride: "2026.12.4");
			unsupported.Should().BeNull();
		}

		[Test]
		public void SafeDestinationComparesTheConfiguredOriginWithItsPort()
		{
			RelayReleaseCheck.SafeDestination("https://dispatch.example.gov:8443/releases", "https://dispatch.example.gov:8443").Should().BeTrue();
			RelayReleaseCheck.SafeDestination("https://dispatch.example.gov/releases", "https://dispatch.example.gov:8443").Should().BeFalse();
			RelayReleaseCheck.SafeDestination("https://dispatch.example.gov:8443/releases", "https://dispatch.example.gov").Should().BeFalse();
			RelayReleaseCheck.SafeDestination("https://user:pass@dispatch.example.gov:8443/releases", "https://dispatch.example.gov:8443").Should().BeFalse();
			RelayReleaseCheck.SafeDestination("https://resgrid.com:8443/changelog").Should().BeFalse();
		}

		[Test]
		public void CalendarVersionsUseAsciiDigitsOnly()
		{
			RelayReleaseCheck.IsCalendarVersion("2026.12.12").Should().BeTrue();
			RelayReleaseCheck.IsCalendarVersion("2026.12.1\u0662").Should().BeFalse();
		}

		[Test]
		public async Task AMissingVersionDropsOnlyItsOwnEntry()
		{
			var mixedReleases = await WhatsNewAsync("""
				{ "Data": { "UpdateAvailable": { "Version": "2026.12.5" }, "Releases": [{ "Title": "No version" }, { "Version": null }, { "Version": "2026.12.4" }] } }
				""");
			mixedReleases.UpdateAvailable.Version.Should().Be("2026.12.5");
			mixedReleases.Releases.Should().ContainSingle(r => r.Version == "2026.12.4");

			var noUpdate = await WhatsNewAsync("""
				{ "Data": { "UpdateAvailable": null, "Releases": [{ "Version": "2026.12.4" }] } }
				""");
			noUpdate.UpdateAvailable.Should().BeNull();
			noUpdate.Releases.Should().ContainSingle();

			static Task<RelayWhatsNewPayload> WhatsNewAsync(string body) => RelayReleaseCheck.CheckWhatsNewAsync(SystemKeyOptions(), null,
				CancellationToken.None, new RecordingHandler(_ => Json(HttpStatusCode.OK, body)), "2026.12.2");
		}

		[Test]
		public async Task AnUpdateWithAnUnusableVersionIsNotReportedAsNoUpdate()
		{
			const string update = """{ "Version": "2026.12.01", "Security": true }""";
			var handler = new RecordingHandler(req => Json(HttpStatusCode.OK, req.RequestUri.AbsolutePath.EndsWith("GetRelayWhatsNew", StringComparison.Ordinal)
				? $$"""{ "Data": { "UpdateAvailable": {{update}}, "Releases": [{ "Version": "2026.12.4" }] } }"""
				: $$"""{ "Data": {{update}} }"""));

			var status = await RelayReleaseCheck.CheckReleasesAsync(SystemKeyOptions(), null, CancellationToken.None, handler, "2026.12.2");

			// No releases either: the caller must not mark them as seen.
			status.Should().Be(new RelayReleaseStatus(false, null, null));
			handler.Requests.Should().HaveCount(2);
		}

		[Test]
		public async Task AnOlderServerIsAskedForTheUpdateAlone()
		{
			var handler = new RecordingHandler(req => req.RequestUri.AbsolutePath.EndsWith("GetRelayWhatsNew", StringComparison.Ordinal)
				? Json(HttpStatusCode.NotFound, "{}")
				: Json(HttpStatusCode.OK, """{ "Data": { "Version": "2026.12.5" } }"""));

			var status = await RelayReleaseCheck.CheckReleasesAsync(SystemKeyOptions(), null, CancellationToken.None, handler, "2026.12.2");

			status.Completed.Should().BeTrue();
			status.Update.Version.Should().Be("2026.12.5");
			status.Releases.Should().BeNull();
		}

		[Test]
		public async Task AServerThatDoesNotAnswerIsNotWaitedForTwice()
		{
			using var handler = new GatedHandler(_ => true, _ => Json(HttpStatusCode.OK, "{}"));

			var status = await RelayReleaseCheck.CheckReleasesAsync(SystemKeyOptions(), null, CancellationToken.None, handler, "2026.12.2",
				TimeSpan.FromMilliseconds(100));

			status.Completed.Should().BeFalse();
			handler.Requests.Should().Be(1);
		}

		[Test]
		public async Task ACheckCancelledDuringARefreshLeavesTheRotatedTokenToTheRelay()
		{
			var folder = Path.Combine(Path.GetTempPath(), "relay-release-check-" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(folder);
			try
			{
				var options = RefreshTokenOptions("refresh-1");
				options.TokenCachePath = Path.Combine(folder, "token.json");
				var redeemed = 0;
				using var handler = new GatedHandler(req => req.RequestUri.AbsolutePath == "/connect/token", req =>
				{
					if (req.RequestUri.AbsolutePath.EndsWith("openid-configuration", StringComparison.Ordinal))
						return Json(HttpStatusCode.OK, """{ "token_endpoint": "https://api.resgrid.test/connect/token" }""");
					if (req.RequestUri.AbsolutePath != "/connect/token")
						return Json(HttpStatusCode.OK, """{ "Data": null }""");
					// The server rotates: each refresh token is good once.
					return Interlocked.Increment(ref redeemed) == 1
						? Json(HttpStatusCode.OK, """{ "access_token": "access", "refresh_token": "refresh-2", "expires_in": 3600 }""")
						: Json(HttpStatusCode.BadRequest, """{ "error": "invalid_grant" }""");
				});
				using var relay = new ResgridV4ApiClient(options, handler);
				using var cancellation = new CancellationTokenSource();

				var check = RelayReleaseCheck.CheckForUpdateAsync(options, cancellation.Token, handler, "2026.12.2");
				await handler.Reached.WaitAsync(TimeSpan.FromSeconds(10));
				await cancellation.CancelAsync();
				(await check.WaitAsync(TimeSpan.FromSeconds(10))).Completed.Should().BeFalse();

				// The replacement token arrives only now, after the check has given up and disposed its client.
				var healthy = relay.IsHealthyAsync();
				handler.Open();
				(await healthy.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
				redeemed.Should().Be(1);
				File.ReadAllText(options.TokenCachePath).Should().Contain("refresh-2");
			}
			finally
			{
				Directory.Delete(folder, recursive: true);
			}
		}

		[Test]
		public async Task NoUpdateIsToldFromAFailedCheck()
		{
			(await CheckAsync(_ => Json(HttpStatusCode.OK, """{ "Data": null }"""))).Should().Be(new RelayUpdateCheckResult(true, null));
			(await CheckAsync(_ => Json(HttpStatusCode.NotFound, "{}"))).Completed.Should().BeFalse();
			(await CheckAsync(_ => throw new HttpRequestException("offline"))).Completed.Should().BeFalse();
			(await CheckAsync(_ => Json(HttpStatusCode.OK, """{ "Data": { "Version": null } }"""))).Completed.Should().BeFalse();

			static Task<RelayUpdateCheckResult> CheckAsync(Func<HttpRequestMessage, HttpResponseMessage> responder) =>
				RelayReleaseCheck.CheckForUpdateAsync(SystemKeyOptions(), CancellationToken.None, new RecordingHandler(responder), "2026.12.2");
		}

		[Test]
		public async Task AMalformedServerUrlOnlyFailsTheCheck()
		{
			var options = SystemKeyOptions();
			options.BaseUrl = "https://[invalid";

			(await RelayReleaseCheck.CheckForUpdateAsync(options, CancellationToken.None, null, "2026.12.2")).Completed.Should().BeFalse();
			(await RelayReleaseCheck.CheckWhatsNewAsync(options, null, CancellationToken.None, null, "2026.12.2")).Should().BeNull();
			RelayReleaseCheck.ReleaseScopeKey(options).Should().BeNull();
		}

		[Test]
		public async Task AnUnwritableTokenCacheOnlyFailsTheCheck()
		{
			var folder = Path.Combine(Path.GetTempPath(), "relay-release-check-" + Guid.NewGuid().ToString("N"));
			var cachePath = Path.Combine(folder, "token.json");
			// A directory where the cache's temporary file goes: writing the token fails after a successful sign-in.
			Directory.CreateDirectory(cachePath + ".tmp");
			try
			{
				var options = RefreshTokenOptions("refresh-1");
				options.TokenCachePath = cachePath;
				var signIns = 0;
				var handler = new RecordingHandler(req =>
				{
					if (req.RequestUri.AbsolutePath.EndsWith("openid-configuration", StringComparison.Ordinal))
						return Json(HttpStatusCode.OK, """{ "token_endpoint": "https://api.resgrid.test/connect/token" }""");
					signIns++;
					return Json(HttpStatusCode.OK, """{ "access_token": "access", "refresh_token": "refresh-2", "expires_in": 3600 }""");
				});

				(await RelayReleaseCheck.CheckAsync(options, CancellationToken.None, handler, "2026.12.2")).Should().BeNull();
				(await RelayReleaseCheck.CheckWhatsNewAsync(options, null, CancellationToken.None, handler, "2026.12.2")).Should().BeNull();
				signIns.Should().Be(2);
			}
			finally
			{
				Directory.Delete(folder, recursive: true);
			}
		}

		[Test]
		public void ReleaseScopeKeyTellsProfilesOnOneClientIdApartWithoutTheirSecrets()
		{
			var first = RelayReleaseCheck.ReleaseScopeKey(RefreshTokenOptions("refresh-1"));
			first.Should().NotBeNullOrWhiteSpace().And.NotContain("refresh-1");
			RelayReleaseCheck.ReleaseScopeKey(RefreshTokenOptions("refresh-1")).Should().Be(first);
			RelayReleaseCheck.ReleaseScopeKey(RefreshTokenOptions("refresh-2")).Should().NotBe(first);
			RelayReleaseCheck.ReleaseScopeKey(RefreshTokenOptions(null)).Should().BeNull();
			RelayReleaseCheck.ReleaseScopeKey(null).Should().BeNull();
		}

		/// <summary>Acts on every request at once, but holds the answers to the matching ones, unless cancelled, until <see cref="Open"/>.</summary>
		private sealed class GatedHandler(Func<HttpRequestMessage, bool> isHeld, Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
		{
			private readonly TaskCompletionSource _reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			private readonly TaskCompletionSource _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			private int _requests;

			public Task Reached => _reached.Task;
			public int Requests => _requests;
			public void Open() => _gate.TrySetResult();

			protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
			{
				Interlocked.Increment(ref _requests);
				var response = responder(request);
				if (isHeld(request))
				{
					_reached.TrySetResult();
					await _gate.Task.WaitAsync(cancellationToken);
				}
				return response;
			}
		}

		private static ResgridApiClientOptions SystemKeyOptions() => new ResgridApiClientOptions
		{
			BaseUrl = "https://api.resgrid.test",
			ClientId = "relay-test",
			ClientSecret = "secret",
			GrantType = ResgridAuthGrantType.SystemApiKey,
			SystemApiKey = "test-key"
		};

		private static ResgridApiClientOptions RefreshTokenOptions(string refreshToken) => new ResgridApiClientOptions
		{
			BaseUrl = "https://api.resgrid.test",
			ClientId = "relay-test",
			ClientSecret = "secret",
			GrantType = ResgridAuthGrantType.RefreshToken,
			RefreshToken = refreshToken
		};

		private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
			new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

		private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
		{
			public List<HttpRequestMessage> Requests { get; } = new List<HttpRequestMessage>();

			protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
			{
				Requests.Add(request);
				return Task.FromResult(responder(request));
			}
		}
	}
}
