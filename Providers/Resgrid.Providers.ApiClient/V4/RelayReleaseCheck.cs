using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Providers.ApiClient.V4;

public sealed record RelayUpdate(string Version, string Destination, string Delivery, bool Security);
public sealed record RelayWhatsNewItem(string Key, string Category, string Title, string BodyText);
public sealed record RelayWhatsNewRelease(string Version, string Title, string SummaryText, DateTimeOffset PublishedOn, bool Security, RelayWhatsNewItem[] Items);
public sealed record RelayWhatsNewPayload(RelayUpdate UpdateAvailable, RelayWhatsNewRelease[] Releases);

/// <summary>Whether the server answered an update check, and the update it reported (null: none).</summary>
public sealed record RelayUpdateCheckResult(bool Completed, RelayUpdate Update)
{
	/// <summary>No usable answer: a development build, a failed request, or an older server without the endpoint.</summary>
	public static readonly RelayUpdateCheckResult Unavailable = new RelayUpdateCheckResult(false, null);
}

/// <summary>The combined check: whether it got an answer, the update, and the releases to show (null: none were obtained).</summary>
public sealed record RelayReleaseStatus(bool Completed, RelayUpdate Update, RelayWhatsNewRelease[] Releases);

public static partial class RelayReleaseCheck
{
	/// <summary>The longest a check waits for the server.</summary>
	private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(8);

	/// <summary>
	/// What's new, or only the update from a server that gives no usable answer to that; both within one deadline, so a
	/// server that does not answer the first request is not waited for again.
	/// </summary>
	public static async Task<RelayReleaseStatus> CheckReleasesAsync(ResgridApiClientOptions options, string sinceVersion,
		CancellationToken cancellationToken, HttpMessageHandler handler = null, string installedVersionOverride = null, TimeSpan? timeout = null)
	{
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		deadline.CancelAfter(timeout ?? CheckTimeout);
		var whatsNew = await CheckWhatsNewAsync(options, sinceVersion, deadline.Token, handler, installedVersionOverride).ConfigureAwait(false);
		if (whatsNew != null)
			return new RelayReleaseStatus(true, whatsNew.UpdateAvailable, whatsNew.Releases);
		if (deadline.IsCancellationRequested)
			return new RelayReleaseStatus(false, null, null);

		var result = await CheckForUpdateAsync(options, deadline.Token, handler, installedVersionOverride).ConfigureAwait(false);
		return new RelayReleaseStatus(result.Completed, result.Update, null);
	}

	public static string InstalledVersion =>
		Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
		?? "0.0.0";

	public static string CurrentPlatform =>
		Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true" ? "docker"
		: OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";

	public static Task<RelayUpdate> CheckAsync(ResgridApiClientOptions options, CancellationToken cancellationToken) =>
		CheckAsync(options, cancellationToken, handler: null, installedVersionOverride: null);

	public static async Task<RelayUpdate> CheckAsync(ResgridApiClientOptions options, CancellationToken cancellationToken,
		HttpMessageHandler handler, string installedVersionOverride = null) =>
		(await CheckForUpdateAsync(options, cancellationToken, handler, installedVersionOverride).ConfigureAwait(false)).Update;

	/// <summary>Like CheckAsync, but tells "no update" from a check that got no usable answer.</summary>
	public static async Task<RelayUpdateCheckResult> CheckForUpdateAsync(ResgridApiClientOptions options, CancellationToken cancellationToken,
		HttpMessageHandler handler = null, string installedVersionOverride = null)
	{
		var installed = string.IsNullOrWhiteSpace(installedVersionOverride) ? InstalledVersion : installedVersionOverride.Trim();
		if (options == null || !CalendarVersion().IsMatch(installed))
			return RelayUpdateCheckResult.Unavailable;
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		deadline.CancelAfter(CheckTimeout);
		try
		{
			using var client = new ResgridV4ApiClient(options, handler);
			var route = $"ReleaseNotes/GetRelayUpdate?platform={CurrentPlatform}&installedVersion={Uri.EscapeDataString(installed)}";
			if (int.TryParse(options.DepartmentId, out var dept) && dept > 0)
				route += $"&departmentId={dept}";
			var result = await client.GetAsync<UpdateResponse>(route, deadline.Token).ConfigureAwait(false);
			if (result.Data == null)
				return new RelayUpdateCheckResult(true, null);
			return HasValidVersion(result.Data.Version) ? new RelayUpdateCheckResult(true, result.Data) : RelayUpdateCheckResult.Unavailable;
		}
		catch (Exception ex) when (IsCheckFailure(ex))
		{
			return RelayUpdateCheckResult.Unavailable;
		}
	}

	public static Task<RelayWhatsNewPayload> CheckWhatsNewAsync(ResgridApiClientOptions options, string sinceVersion, CancellationToken cancellationToken) =>
		CheckWhatsNewAsync(options, sinceVersion, cancellationToken, handler: null, installedVersionOverride: null);

	public static async Task<RelayWhatsNewPayload> CheckWhatsNewAsync(ResgridApiClientOptions options, string sinceVersion,
		CancellationToken cancellationToken, HttpMessageHandler handler, string installedVersionOverride = null)
	{
		var installed = string.IsNullOrWhiteSpace(installedVersionOverride) ? InstalledVersion : installedVersionOverride.Trim();
		if (options == null || !CalendarVersion().IsMatch(installed))
			return null;
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		deadline.CancelAfter(CheckTimeout);
		try
		{
			using var client = new ResgridV4ApiClient(options, handler);
			var route = $"ReleaseNotes/GetRelayWhatsNew?platform={CurrentPlatform}&installedVersion={Uri.EscapeDataString(installed)}";
			if (!string.IsNullOrWhiteSpace(sinceVersion) && CalendarVersion().IsMatch(sinceVersion.Trim()))
				route += $"&sinceVersion={Uri.EscapeDataString(sinceVersion.Trim())}";
			if (int.TryParse(options.DepartmentId, out var dept) && dept > 0)
				route += $"&departmentId={dept}";
			var result = await client.GetAsync<WhatsNewResponse>(route, deadline.Token).ConfigureAwait(false);
			if (result?.Data == null)
				return null;
			// An update without a usable version is not "no update": no usable answer, as in CheckForUpdateAsync.
			var update = result.Data.UpdateAvailable;
			if (update != null && !HasValidVersion(update.Version))
				return null;
			var releases = new List<RelayWhatsNewRelease>();
			foreach (var r in result.Data.Releases ?? Array.Empty<RelayWhatsNewRelease>())
			{
				if (r != null && HasValidVersion(r.Version))
					releases.Add(r with { Items = r.Items ?? Array.Empty<RelayWhatsNewItem>() });
			}
			return new RelayWhatsNewPayload(update, releases.ToArray());
		}
		catch (Exception ex) when (IsCheckFailure(ex))
		{
			// Older Core servers return 404; treat gracefully as unsupported.
			return null;
		}
	}

	/// <summary>
	/// What a check may fail with. The I/O and access errors come from the token cache: a sign-in for an optional check must
	/// not stop the relay because the rotated token could not be written. A FormatException is a malformed server URL.
	/// </summary>
	private static bool IsCheckFailure(Exception ex) =>
		ex is HttpRequestException or OperationCanceledException or ResgridAuthenticationException or ArgumentException or
			InvalidOperationException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException or
			FormatException or NotSupportedException;

	/// <summary>
	/// Names the credential the releases were shown to, for the last-seen marker: by the client's credential scope (a hash),
	/// since profiles can share a server and client id with no department set. Null when the profile cannot be identified.
	/// </summary>
	public static string ReleaseScopeKey(ResgridApiClientOptions options)
	{
		if (options == null)
			return null;
		try
		{
			using var client = new ResgridV4ApiClient(options);
			return $"{client.CredentialScope}|{options.DepartmentId?.Trim()}|{CurrentPlatform}";
		}
		catch (Exception ex) when (IsCheckFailure(ex))
		{
			return null;
		}
	}

	public static bool SafeDestination(string url, string serverBaseUrl = null)
	{
		if (!Uri.TryCreate(url, UriKind.Absolute, out var target) || target.Scheme != "https" ||
			!string.IsNullOrEmpty(target.UserInfo))
			return false;

		// The configured server's own origin, on whichever port it uses.
		if (!string.IsNullOrWhiteSpace(serverBaseUrl) && Uri.TryCreate(serverBaseUrl, UriKind.Absolute, out var server) &&
			server.Scheme == "https" && target.Port == server.Port && target.Host.Equals(server.Host, StringComparison.OrdinalIgnoreCase))
			return true;

		if (!target.IsDefaultPort)
			return false;

		if (target.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
			return target.AbsolutePath.StartsWith("/Resgrid/Relay/releases/", StringComparison.OrdinalIgnoreCase);

		return target.Host.Equals("resgrid.com", StringComparison.OrdinalIgnoreCase) ||
			target.Host.EndsWith(".resgrid.com", StringComparison.OrdinalIgnoreCase);
	}

	public static bool IsCalendarVersion(string value) => !string.IsNullOrWhiteSpace(value) && CalendarVersion().IsMatch(value.Trim());

	/// <summary>A version from a response, which may lack it.</summary>
	private static bool HasValidVersion(string version) => version != null && CalendarVersion().IsMatch(version);

	// The release workflow's format: ASCII digits only, which \d is not.
	[GeneratedRegex(@"\A20[0-9]{2}\.(?:1[0-2]|[1-9])\.[1-9][0-9]?\z", RegexOptions.CultureInvariant)]
	private static partial Regex CalendarVersion();

	private sealed record UpdateResponse(RelayUpdate Data);
	private sealed record WhatsNewResponse(RelayWhatsNewPayload Data);
}
