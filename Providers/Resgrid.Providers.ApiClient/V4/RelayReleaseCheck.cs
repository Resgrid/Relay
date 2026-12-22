using System;
using System.Collections.Generic;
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

public static partial class RelayReleaseCheck
{
	public static string InstalledVersion =>
		Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
		?? "0.0.0";

	public static string CurrentPlatform =>
		Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true" ? "docker"
		: OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";

	public static Task<RelayUpdate> CheckAsync(ResgridApiClientOptions options, CancellationToken cancellationToken) =>
		CheckAsync(options, cancellationToken, handler: null, installedVersionOverride: null);

	public static async Task<RelayUpdate> CheckAsync(ResgridApiClientOptions options, CancellationToken cancellationToken,
		HttpMessageHandler handler, string installedVersionOverride = null)
	{
		var installed = string.IsNullOrWhiteSpace(installedVersionOverride) ? InstalledVersion : installedVersionOverride.Trim();
		if (options == null || !CalendarVersion().IsMatch(installed))
			return null;
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		deadline.CancelAfter(TimeSpan.FromSeconds(8));
		try
		{
			using var client = new ResgridV4ApiClient(options, handler);
			var route = $"ReleaseNotes/GetRelayUpdate?platform={CurrentPlatform}&installedVersion={Uri.EscapeDataString(installed)}";
			if (int.TryParse(options.DepartmentId, out var dept) && dept > 0)
				route += $"&departmentId={dept}";
			var result = await client.GetAsync<UpdateResponse>(route, deadline.Token).ConfigureAwait(false);
			return result?.Data is { } update && CalendarVersion().IsMatch(update.Version) ? update : null;
		}
		catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or
			ResgridAuthenticationException or ArgumentException or InvalidOperationException or System.Text.Json.JsonException)
		{
			return null;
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
		deadline.CancelAfter(TimeSpan.FromSeconds(8));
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
			var update = result.Data.UpdateAvailable is { } u && CalendarVersion().IsMatch(u.Version) ? u : null;
			var releases = new List<RelayWhatsNewRelease>();
			foreach (var r in result.Data.Releases ?? Array.Empty<RelayWhatsNewRelease>())
			{
				if (r != null && CalendarVersion().IsMatch(r.Version))
					releases.Add(r with { Items = r.Items ?? Array.Empty<RelayWhatsNewItem>() });
			}
			return new RelayWhatsNewPayload(update, releases.ToArray());
		}
		catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or
			ResgridAuthenticationException or ArgumentException or InvalidOperationException or System.Text.Json.JsonException)
		{
			// Older Core servers return 404; treat gracefully as unsupported.
			return null;
		}
	}

	public static bool SafeDestination(string url, string serverBaseUrl = null)
	{
		if (!Uri.TryCreate(url, UriKind.Absolute, out var target) || target.Scheme != "https" ||
			!target.IsDefaultPort || !string.IsNullOrEmpty(target.UserInfo))
			return false;

		if (target.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
			return target.AbsolutePath.StartsWith("/Resgrid/Relay/releases/", StringComparison.OrdinalIgnoreCase);

		if (target.Host.Equals("resgrid.com", StringComparison.OrdinalIgnoreCase) ||
			target.Host.EndsWith(".resgrid.com", StringComparison.OrdinalIgnoreCase))
			return true;

		if (!string.IsNullOrWhiteSpace(serverBaseUrl) && Uri.TryCreate(serverBaseUrl, UriKind.Absolute, out var server) &&
			server.Scheme == "https" && target.Host.Equals(server.Host, StringComparison.OrdinalIgnoreCase))
			return true;

		return false;
	}

	public static bool IsCalendarVersion(string value) => !string.IsNullOrWhiteSpace(value) && CalendarVersion().IsMatch(value.Trim());

	[GeneratedRegex(@"\A20\d\d\.(?:1[0-2]|[1-9])\.[1-9]\d?\z", RegexOptions.CultureInvariant)]
	private static partial Regex CalendarVersion();

	private sealed record UpdateResponse(RelayUpdate Data);
	private sealed record WhatsNewResponse(RelayWhatsNewPayload Data);
}
