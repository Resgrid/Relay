using FluentAssertions;
using NUnit.Framework;
using Resgrid.Providers.ApiClient.V4;
using System;
using System.Collections.Generic;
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
