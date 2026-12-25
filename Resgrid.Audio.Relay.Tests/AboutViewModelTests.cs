using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Audio.Relay.Services;
using Resgrid.Audio.Relay.ViewModels;
using Resgrid.Audio.Relay.Views;
using Resgrid.Providers.ApiClient.V4;
using Serilog;

namespace Resgrid.Audio.Relay.Tests
{
	/// <summary>The About screen's update check and its inline release list.</summary>
	[TestFixture]
	public class AboutViewModelTests
	{
		[Test]
		public async Task ACheckWithoutAnAnswerIsNotReportedAsNoUpdate()
		{
			// No configuration, so there is no server to ask.
			var about = CreateViewModel();

			await about.CheckForUpdateCommand.ExecuteAsync(null);

			about.UpdateStatus.Should().Contain("unavailable").And.NotContain("No update");
		}

		[Test, Apartment(ApartmentState.STA)]
		public void ReleaseItemsAreShownWhenTheReleaseHasNoSummary()
		{
			var about = CreateViewModel();
			about.WhatsNewReleases.Add(new RelayWhatsNewRelease("2026.12.4", "Relay 2026.12.4", "", DateTimeOffset.UnixEpoch, true,
				new[] { new RelayWhatsNewItem("k1", "Security", "Token handling", "Closes a token leak.") }));

			var view = new AboutView(about);
			view.Measure(new Size(800, 2000));
			view.Arrange(new Rect(0, 0, 800, 2000));
			view.UpdateLayout();

			TextsIn(view).Should().Contain(new[] { "Relay 2026.12.4", "Token handling", "Closes a token leak." });
		}

		private static AboutViewModel CreateViewModel() => new AboutViewModel(new DesktopSettingsService(
			new LoggerConfiguration().CreateLogger(), Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "desktop.json")));

		private static string[] TextsIn(DependencyObject root) =>
			Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(root))
				.Select(i => VisualTreeHelper.GetChild(root, i))
				.SelectMany(child => (child is TextBlock text ? new[] { text.Text } : Array.Empty<string>()).Concat(TextsIn(child)))
				.ToArray();
	}
}
