using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using SkiaSharp;

using System.Security.Cryptography;

namespace VsixGallery.Tests;

public class PackageHelperTests
{
	[Fact]
	public void ValidationRules_HaveUniqueCodesAndJustifications()
	{
		Assert.Equal(
			ValidationRules.All.Count,
			ValidationRules.All.Select(rule => rule.Code).Distinct(StringComparer.Ordinal).Count());
		Assert.All(ValidationRules.All, rule =>
		{
			Assert.False(string.IsNullOrWhiteSpace(rule.Requirement));
			Assert.False(string.IsNullOrWhiteSpace(rule.Justification));
		});
	}

	[Fact]
	public async Task ProcessVsix_PublishesPackageAndInvalidatesGalleryCache()
	{
		const string id = "Example.Extension";
		using TemporaryGallery gallery = new();
		byte[] vsix = TestVsix.Create(id, "1.2.3");
		using MemoryStream stream = new(vsix);
		FormFile file = new(stream, 0, stream.Length, "file", "example.vsix");

		Package package = await gallery.Helper.ProcessVsix(
			file,
			"https://github.com/example/project",
			"issues",
			string.Empty,
			cancellationToken: CancellationToken.None);

		Assert.Equal(id, package.ID);
		Assert.Equal("1.2.3", package.Version);
		Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(vsix)), package.Sha256);
		Assert.True(package.ManageTokenIncludedInUrl);
		Assert.StartsWith("/extension/Example.Extension/manage?token=", package.ManageUrl);
		Assert.Equal(1, gallery.CacheVersion.Value);
		Assert.Equal([
			PackageHelper.GalleryCacheTag,
			GalleryCacheVersion.ExtensionTag(id),
			GalleryCacheVersion.AuthorTag("Example Publisher"),
		], gallery.OutputCache.EvictedTags);

		string packageFolder = Path.Combine(gallery.Root, "Example.Extension");
		Assert.True(File.Exists(Path.Combine(packageFolder, "extension.vsix")));
		string metadata = File.ReadAllText(Path.Combine(packageFolder, "extension.json"));
		Assert.DoesNotContain("ManageUrl", metadata, StringComparison.Ordinal);
		Assert.DoesNotContain("ManageTokenIncludedInUrl", metadata, StringComparison.Ordinal);

		string token = Uri.UnescapeDataString(package.ManageUrl!.Split("?token=", 2)[1]);
		Assert.True(gallery.Helper.ValidateManageToken(id, token));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task ProcessVsix_SlowIntakeDoesNotBlockOtherMutations(bool pauseMultipartCompletion)
	{
		using TemporaryGallery gallery = new();
		TaskCompletionSource paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
		TaskCompletionSource resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
		async Task PauseAsync(CancellationToken cancellationToken)
		{
			paused.SetResult();
			await resume.Task.WaitAsync(cancellationToken);
		}
		using PausedUploadStream stream = new(TestVsix.Create("Slow.Extension", "1.0"),
			pauseMultipartCompletion ? null : PauseAsync);
		async Task<(string, string)> CompleteUploadAsync()
		{
			await PauseAsync(CancellationToken.None);
			return (string.Empty, string.Empty);
		}
		Task<Package> slowUpload = gallery.Helper.ProcessVsix(stream, "", "", "",
			completeUpload: pauseMultipartCompletion ? CompleteUploadAsync : null);
		try
		{
			await paused.Task.WaitAsync(TimeSpan.FromSeconds(10));
			Assert.Null(gallery.Helper.GetPackage("Slow.Extension"));
			await gallery.PublishAsync("Fast.Extension", "1.0", "secret").WaitAsync(TimeSpan.FromSeconds(10));
			await Task.Run(() => gallery.Helper.SoftDelete("Fast.Extension")).WaitAsync(TimeSpan.FromSeconds(10));
			TrashedPackage trashed = Assert.Single(gallery.Helper.ListTrash());
			Assert.True(await Task.Run(() => gallery.Helper.Restore(trashed.TrashFolder)).WaitAsync(TimeSpan.FromSeconds(10)));
			Assert.False(slowUpload.IsCompleted);
		}
		finally
		{
			resume.TrySetResult();
			await slowUpload;
		}
		Assert.NotNull(gallery.Helper.GetPackage("Slow.Extension"));
		Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(gallery.Root, PackageHelper.StagingFolderName)));
	}

	[Fact]
	public async Task ProcessVsix_CanceledIntakeCleansStagingAndAllowsNextUpload()
	{
		using TemporaryGallery gallery = new();
		using CancellationTokenSource cancellation = new();
		TaskCompletionSource paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
		using PausedUploadStream stream = new(TestVsix.Create("Canceled.Extension", "1.0"), async token =>
		{
			paused.SetResult();
			await Task.Delay(Timeout.Infinite, token);
		});
		Task<Package> upload = gallery.Helper.ProcessVsix(stream, "", "", "", cancellationToken: cancellation.Token);
		await paused.Task.WaitAsync(TimeSpan.FromSeconds(10));
		cancellation.Cancel();
		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => upload);
		Assert.Null(gallery.Helper.GetPackage("Canceled.Extension"));
		Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(gallery.Root, PackageHelper.StagingFolderName)));
		await gallery.PublishAsync("Next.Extension", "1.0", "secret").WaitAsync(TimeSpan.FromSeconds(10));
	}

	[Fact]
	public async Task ProcessVsix_ValidatesOriginalIconBeforeResizing()
	{
		using TemporaryGallery gallery = new();
		byte[] onePixelPng = Convert.FromBase64String(
			"iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
		byte[] vsix = TestVsix.Create(
			"Small.Icon",
			"1.0",
			iconPath: "icon.png",
			iconBytes: onePixelPng);
		using MemoryStream stream = new(vsix);
		FormFile file = new(stream, 0, stream.Length, "file", "small-icon.vsix");

		Package package = await gallery.Helper.ProcessVsix(
			file,
			string.Empty,
			string.Empty,
			string.Empty,
			cancellationToken: CancellationToken.None);

		Assert.Contains(package.Validation, finding => finding.Code == "icon.invalid-dimensions");
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task ProcessVsix_UsesContainedIconPathForUntrustedVersion(bool validIcon)
	{
		using TemporaryGallery gallery = new();
		byte[] iconBytes = validIcon
			? CreateSolidPng(new SKColor(20, 25, 35))
			: [0x01, 0x02, 0x03];
		byte[] vsix = TestVsix.Create(
			"Traversal.Icon",
			"../../../outside",
			iconPath: "icon.png",
			iconBytes: iconBytes);
		using MemoryStream stream = new(vsix);
		FormFile file = new(stream, 0, stream.Length, "file", "traversal-icon.vsix");

		Package package = await gallery.Helper.ProcessVsix(
			file,
			string.Empty,
			string.Empty,
			string.Empty,
			cancellationToken: CancellationToken.None);

		string packageFolder = Path.Combine(gallery.Root, "Traversal.Icon");
		Assert.StartsWith("/extensions/Traversal.Icon/icon-", package.Icon, StringComparison.Ordinal);
		Assert.True(File.Exists(Path.Combine(packageFolder, Path.GetFileName(package.Icon))));
		Assert.False(File.Exists(Path.Combine(gallery.Root, "outside.webp")));
		Assert.False(File.Exists(Path.Combine(gallery.Root, "outside.png")));
	}

	[Fact]
	public async Task ProcessVsix_ResolvesWindowsStyleManifestIconPath()
	{
		using TemporaryGallery gallery = new();
		byte[] onePixelPng = Convert.FromBase64String(
			"iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
		byte[] vsix = TestVsix.Create(
			"Nested.Icon",
			"1.0",
			iconPath: @"Resources\Icon.png",
			iconBytes: onePixelPng);
		using MemoryStream stream = new(vsix);
		FormFile file = new(stream, 0, stream.Length, "file", "nested-icon.vsix");

		Package package = await gallery.Helper.ProcessVsix(
			file,
			string.Empty,
			string.Empty,
			string.Empty,
			cancellationToken: CancellationToken.None);

		Assert.DoesNotContain(package.Validation, finding => finding.Code == "icon.file-missing");
	}

	[Fact]
	public void Validate_AllowsHighResolutionIcon()
	{
		using TemporaryGallery gallery = new();
		string iconPath = Path.Combine(gallery.Root, "icon.png");
		byte[] pngHeader = new byte[24];
		new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(pngHeader, 0);
		pngHeader[18] = 0x01;
		pngHeader[22] = 0x01;
		File.WriteAllBytes(iconPath, pngHeader);
		Package package = new()
		{
			ID = "Example.Extension",
			Name = "Example Extension",
			Author = "Example Publisher",
			Version = "1.0",
			Description = "A sufficiently detailed extension description for validation.",
			Icon = "icon.png",
		};

		gallery.Helper.Validate(package, gallery.Root);

		Assert.Equal(256, package.IconWidth);
		Assert.Equal(256, package.IconHeight);
		Assert.DoesNotContain(package.Validation, finding =>
			finding.Code == "icon.invalid-dimensions");
	}

	[Fact]
	public void Validate_RejectsWebpSourceIcon()
	{
		using TemporaryGallery gallery = new();
		Package package = new()
		{
			ID = "Example.Extension",
			Name = "Example Extension",
			Author = "Example Publisher",
			Version = "1.0",
			Description = "A sufficiently detailed extension description for validation.",
			Icon = "icon.webp",
		};

		gallery.Helper.Validate(package, gallery.Root);

		Assert.Contains(package.Validation, finding =>
			finding.Code == "icon.unsupported-format");
	}

	[Fact]
	public void Validate_AllowsGalleryGeneratedWebpIcon()
	{
		using TemporaryGallery gallery = new();
		Package package = new()
		{
			ID = "Example.Extension",
			Name = "Example Extension",
			Author = "Example Publisher",
			Version = "1.0",
			Description = "A sufficiently detailed extension description for validation.",
			Icon = "icon-1.0.webp",
		};

		gallery.Helper.Validate(package);

		Assert.DoesNotContain(package.Validation, finding =>
			finding.Code == "icon.unsupported-format");
	}

	[Fact]
	public void Validate_WarnsWhenIconHasLowThemeContrast()
	{
		using TemporaryGallery gallery = new();
		string darkIconPath = Path.Combine(gallery.Root, "dark.png");
		string lightIconPath = Path.Combine(gallery.Root, "light.png");
		WriteSolidPng(darkIconPath, new SKColor(20, 25, 35));
		WriteSolidPng(lightIconPath, new SKColor(250, 250, 250));

		Package darkPackage = CreateValidPackage("dark.png");
		Package lightPackage = CreateValidPackage("light.png");

		gallery.Helper.Validate(darkPackage, gallery.Root);
		gallery.Helper.Validate(lightPackage, gallery.Root);

		Assert.Contains(darkPackage.Validation, finding =>
			finding.Code == "icon.low-contrast-dark-theme");
		Assert.DoesNotContain(darkPackage.Validation, finding =>
			finding.Code == "icon.low-contrast-light-theme");
		Assert.Contains(lightPackage.Validation, finding =>
			finding.Code == "icon.low-contrast-light-theme");
		Assert.DoesNotContain(lightPackage.Validation, finding =>
			finding.Code == "icon.low-contrast-dark-theme");
	}

	[Fact]
	public void Validate_DoesNotWarnWhenIconHasChromaticContrast()
	{
		using TemporaryGallery gallery = new();
		string purpleIconPath = Path.Combine(gallery.Root, "purple.png");
		string yellowIconPath = Path.Combine(gallery.Root, "yellow.png");
		WriteSolidPng(purpleIconPath, new SKColor(104, 33, 122));
		WriteSolidPng(yellowIconPath, new SKColor(250, 250, 0));

		Package purplePackage = CreateValidPackage("purple.png");
		Package yellowPackage = CreateValidPackage("yellow.png");

		gallery.Helper.Validate(purplePackage, gallery.Root);
		gallery.Helper.Validate(yellowPackage, gallery.Root);

		Assert.DoesNotContain(purplePackage.Validation, finding =>
			finding.Code == "icon.low-contrast-dark-theme");
		Assert.DoesNotContain(yellowPackage.Validation, finding =>
			finding.Code == "icon.low-contrast-light-theme");
	}

	[Fact]
	public void Validate_PreservesSourceIconContrastWarningAfterGalleryConversion()
	{
		using TemporaryGallery gallery = new();
		Package package = CreateValidPackage("icon-1.0.webp");
		package.Validation =
		[
			ValidationFinding.Warning(
				"icon.low-contrast-dark-theme",
				"Most of the icon has low contrast on dark backgrounds."),
		];

		gallery.Helper.Validate(package);

		Assert.Contains(package.Validation, finding =>
			finding.Code == "icon.low-contrast-dark-theme");
	}

	[Fact]
	public void Validate_ReturnsStructuredManifestAndUrlWarnings()
	{
		using TemporaryGallery gallery = new();
		Package package = new()
		{
			ID = "Example.Extension",
			Name = " ",
			Author = "",
			Version = "1.0",
			Description = " ",
			Repo = "http://example.com/project",
		};

		gallery.Helper.Validate(package, gallery.Root);

		Assert.Contains(package.Validation, finding =>
			finding is { Severity: "warning", Code: "manifest.name-missing" });
		Assert.Contains(package.Validation, finding => finding.Code == "manifest.publisher-missing");
		Assert.Contains(package.Validation, finding => finding.Code == "description.missing");
		Assert.Contains(package.Validation, finding => finding.Code == "url.repository-insecure");
	}

	[Fact]
	public void Validate_NormalizesRelativeIssueTrackerAndRemovesStaleWarning()
	{
		using TemporaryGallery gallery = new();
		Package package = new()
		{
			ID = "Example.Extension",
			Name = "Example Extension",
			Author = "Example Publisher",
			Version = "1.0",
			Description = "A sufficiently detailed extension description for validation.",
			Repo = "https://github.com/example/project",
			IssueTracker = "issues/",
			Validation =
			[
				ValidationFinding.Warning(
					"url.issue-tracker-invalid",
					"The issue tracker URL is invalid."),
			],
		};

		gallery.Helper.Validate(package, gallery.Root);

		Assert.Equal("https://github.com/example/project/issues/", package.IssueTracker);
		Assert.DoesNotContain(package.Validation, finding =>
			finding.Code == "url.issue-tracker-invalid");
	}

	private static Package CreateValidPackage(string icon) => new()
	{
		ID = "Example.Extension",
		Name = "Example Extension",
		Author = "Example Publisher",
		Version = "1.0",
		Description = "A sufficiently detailed extension description for validation.",
		Icon = icon,
	};

	private static void WriteSolidPng(string path, SKColor color)
	{
		File.WriteAllBytes(path, CreateSolidPng(color));
	}

	private static byte[] CreateSolidPng(SKColor color)
	{
		using SKBitmap bitmap = new(128, 128);
		bitmap.Erase(color);
		using SKImage image = SKImage.FromBitmap(bitmap);
		using SKData data = image.Encode(SKEncodedImageFormat.Png, 100);
		return data.ToArray();
	}

	[Fact]
	public async Task ProcessVsix_RepublishPreservesExistingManageToken()
	{
		using TemporaryGallery gallery = new();
		const string token = "publisher-secret";

		await gallery.PublishAsync("Example.Extension", "1.0", token);
		Package updated = await gallery.PublishAsync("Example.Extension", "2.0", manageToken: null);

		Assert.Equal("2.0", gallery.Helper.GetPackage("Example.Extension")!.Version);
		Assert.True(gallery.Helper.ValidateManageToken("Example.Extension", token));
		Assert.False(updated.ManageTokenIncludedInUrl);
		Assert.Equal("/extension/Example.Extension/manage", updated.ManageUrl);
		Assert.Null(gallery.Helper.GetPackage("Example.Extension")!.ManageUrl);
		Assert.Same(gallery.Helper.PackageCache, gallery.Helper.PackageCache);
		Package authorPackage = Assert.Single(gallery.Helper.GetPackagesByAuthor("example publisher"));
		Assert.Equal("Example.Extension", authorPackage.ID);
		Assert.Equal(2, gallery.CacheVersion.Value);
		Assert.Empty(Directory.EnumerateDirectories(
			Path.Combine(gallery.Root, PackageHelper.StagingFolderName)));
		Assert.Empty(Directory.EnumerateDirectories(
			Path.Combine(gallery.Root, PackageHelper.RollbackFolderName)));
	}

	[Fact]
	public async Task TrashLifecycle_RemovesRestoresAndPermanentlyDeletesPackage()
	{
		using TemporaryGallery gallery = new();
		await gallery.PublishAsync("Example.Extension", "1.0", "publisher-secret");

		gallery.Helper.SoftDelete("Example.Extension");

		Assert.Null(gallery.Helper.GetPackage("Example.Extension"));
		Assert.Empty(gallery.Helper.GetPackagesByAuthor("Example Publisher"));
		TrashedPackage trashed = Assert.Single(gallery.Helper.ListTrash());
		Assert.Equal("Example.Extension", trashed.Package.ID);

		Assert.True(gallery.Helper.Restore(trashed.TrashFolder));
		Assert.NotNull(gallery.Helper.GetPackage("Example.Extension"));
		Assert.Single(gallery.Helper.GetPackagesByAuthor("EXAMPLE PUBLISHER"));
		Assert.True(gallery.Helper.ValidateManageToken("Example.Extension", "publisher-secret"));

		gallery.Helper.SoftDelete("Example.Extension");
		TrashedPackage deletedAgain = Assert.Single(gallery.Helper.ListTrash());
		Assert.True(gallery.Helper.HardDelete(deletedAgain.TrashFolder));
		Assert.Empty(gallery.Helper.ListTrash());
		Assert.False(gallery.Helper.Restore("../Example.Extension"));
		Assert.Equal(4, gallery.CacheVersion.Value);
	}

	private sealed class PausedUploadStream(byte[] bytes, Func<CancellationToken, Task>? pause) : MemoryStream(bytes)
	{
		public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
		{
			if (pause is not null)
			{
				await pause(cancellationToken);
			}
			await base.CopyToAsync(destination, bufferSize, cancellationToken);
		}
	}

	private sealed class TemporaryGallery : IDisposable
	{
		public TemporaryGallery()
		{
			Root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(Root);
			OutputCache = new RecordingOutputCacheStore();
			CacheVersion = new GalleryCacheVersion();
			Helper = new PackageHelper(
				new TestWebHostEnvironment(Root),
				Options.Create(new ExtensionsOptions
				{
					Directory = Root,
					RemoveOldExtensions = false,
					ValidateLicenses = false,
				}),
				NullLogger<PackageHelper>.Instance,
				OutputCache,
				CacheVersion);
		}

		public string Root { get; }
		public PackageHelper Helper { get; }
		public RecordingOutputCacheStore OutputCache { get; }
		public GalleryCacheVersion CacheVersion { get; }

		public async Task<Package> PublishAsync(string id, string version, string? manageToken)
		{
			byte[] vsix = TestVsix.Create(id, version);
			using MemoryStream stream = new(vsix);
			FormFile file = new(stream, 0, stream.Length, "file", $"{id}.vsix");
			return await Helper.ProcessVsix(
				file,
				string.Empty,
				string.Empty,
				string.Empty,
				manageToken,
				CancellationToken.None);
		}

		public void Dispose()
		{
			(Helper.FileProvider as IDisposable)?.Dispose();
			Directory.Delete(Root, recursive: true);
		}
	}

	private sealed class RecordingOutputCacheStore : IOutputCacheStore
	{
		public List<string> EvictedTags { get; } = [];

		public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken) =>
			ValueTask.FromResult<byte[]?>(null);

		public ValueTask SetAsync(
			string key,
			byte[] value,
			string[]? tags,
			TimeSpan validFor,
			CancellationToken cancellationToken) =>
			ValueTask.CompletedTask;

		public ValueTask EvictByTagAsync(string tag, CancellationToken cancellationToken)
		{
			EvictedTags.Add(tag);
			return ValueTask.CompletedTask;
		}
	}

	private sealed class TestWebHostEnvironment(string root) : IWebHostEnvironment
	{
		public string ApplicationName { get; set; } = "VsixGallery.Tests";
		public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
		public string ContentRootPath { get; set; } = root;
		public string EnvironmentName { get; set; } = "Test";
		public string WebRootPath { get; set; } = root;
		public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
	}
}
