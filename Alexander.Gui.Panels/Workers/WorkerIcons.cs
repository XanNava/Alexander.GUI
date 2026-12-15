using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Alexander.Gui.Panels.Workers;

// What a worker's icon is once its own choice and its parent's are weighed: Kind is a theme's name ("candy": the
// theme's icon.html draws it from Seed - IconRender) or "image" (ImageFile, a picture kept in the banners folder).
// ForFolder: the folder the worker's .wrk is in takes it as its icon in the Storage tree. From: the worker the
// choice was made on (a sub-worker without an icon of its own shows its parent's, Inherited).
public sealed record WorkerIconSpec(string Kind, string Seed, string? ImageFile, bool ForFolder, string From, bool Inherited) {
	public bool IsImage => Kind == WorkerRowLook.IconImage;

	// Two workers with the same key draw the same picture (and share one render).
	public string Key => IsImage ? $"image|{ImageFile}" : $"{Kind}|{Seed}";
}

// The icons of workers: the Workers list shows one beside a row's eye, the Storage tree gives it to the folder.
// The look's choice is kept with the rest of the worker's look (WorkerRowLook, state "workers.looks"); this works
// out what a row shows, where its picture is and how it gets there. A theme's picture is drawn in the background
// (IconRender, Chrome, headless); until it is there - or when it can't be - the row shows a plain coloured tile with
// the worker's first letter, and the folder its normal icon.
internal static class WorkerIcons {
	// Posted (Host.Shared) when anybody's icon choice changed: the Storage tree reads the folders' icons again.
	public const string ChangedKey = "workers.looks.changed";

	public const string DefaultTheme = "candy";

	private const string LooksKey = "workers.looks";
	private const string OrderKey = "workers.order";
	private const int MaxSeed = 64;

	// Rendered once at this size and shown smaller: the row's tile and the tree's icon share one picture.
	public const int Size = IconRender.DefaultSize;

	// The themes to offer: those with an icon page, and always the candy one (its page may come later).
	public static IReadOnlyList<string> Themes() {
		var themes = IconRender.Themes().ToList();

		if (!themes.Contains(DefaultTheme, StringComparer.OrdinalIgnoreCase)) {
			themes.Insert(0, DefaultTheme);
		}

		return themes;
	}

	// A worker's name as the page's seed: trimmed and short (only ever a name the user's own files carry).
	public static string SeedOf(string name) {
		var seed = name.Trim();
		return seed.Length > MaxSeed ? seed[..MaxSeed] : seed;
	}

	// The icon of a worker with this look and name; inherited = what its parent shows (null = nothing).
	public static WorkerIconSpec? Resolve(WorkerRowLook? look, string name, WorkerIconSpec? inherited) {
		if (look?.Icon is not { Length: > 0 } icon) {
			return inherited is null ? null : inherited with { Inherited = true };
		}

		if (icon == WorkerRowLook.IconNone) {
			return null;
		}

		if (icon == WorkerRowLook.IconImage) {
			return string.IsNullOrEmpty(look.IconFile) ? null : new WorkerIconSpec(icon, SeedOf(name), look.IconFile, look.IconForFolder, name, false);
		}

		return new WorkerIconSpec(icon, SeedOf(look.IconSeed ?? name), null, look.IconForFolder, name, false);
	}

	// The picture, when it is there already: the kept image, or the theme's rendered PNG. Nothing is drawn here.
	public static string? PathOf(WorkerIconSpec spec) {
		if (spec.IsImage) {
			return spec.ImageFile is { Length: > 0 } file && File.Exists(WorkerLooks.PathOf(file)) ? WorkerLooks.PathOf(file) : null;
		}

		return IconRender.PageOf(spec.Kind) is { } page ? IconRender.Cached(page, spec.Seed, Size) : null;
	}

	// done gets the picture's path (null = there is none: no page, no Chrome, the render failed) - at once when it
	// is there, else from another thread when the background render is over. Returns what stopped it from trying.
	public static string? Request(WorkerIconSpec spec, Action<string?> done) {
		if (spec.IsImage) {
			done(PathOf(spec));
			return null;
		}

		if (IconRender.PageOf(spec.Kind) is not { } page) {
			done(null);
			return $"no icon page for the {spec.Kind} theme";
		}

		IconRender.Request(page, spec.Seed, Size, done);
		return null;
	}

	public static string Letter(string seed) {
		var text = seed.Trim();
		return text.Length == 0 ? "?" : char.ToUpperInvariant(text[0]).ToString();
	}

	public static Windows.UI.Color TileColor(string seed) {
		var (red, green, blue) = IconRender.TileColour(seed);
		return Windows.UI.Color.FromArgb(255, red, green, blue);
	}

	// A folder's key in the maps here: its full path, lower case, no trailing separator.
	public static string FolderKey(string folder) {
		return Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)).ToLowerInvariant();
	}

	// The icon each folder gets: the icon of the first worker in it (in the list's order) that has one of its own
	// and wants it for the folder. Read from the saved looks; a worker whose file is gone doesn't count.
	public static Dictionary<string, WorkerIconSpec> FolderMap(IPanelHost host) {
		var looks = host.LoadState<WorkerLooksState>(LooksKey).Workers;

		if (looks.Count == 0) {
			return [];
		}

		var order = host.LoadState<WorkerOrderState>(OrderKey).Folders;
		var best = new Dictionary<string, (int Rank, string Key, WorkerIconSpec Spec)>(StringComparer.OrdinalIgnoreCase);

		foreach (var (key, look) in looks) {
			if (!look.IconForFolder || string.IsNullOrEmpty(look.Icon) || look.Icon == WorkerRowLook.IconNone) {
				continue;
			}

			if (Resolve(look, Path.GetFileNameWithoutExtension(key), null) is not { } spec || Path.GetDirectoryName(key) is not { Length: > 0 } folder || !File.Exists(key)) {
				continue;
			}

			var folderKey = FolderKey(folder);
			var names = order.GetValueOrDefault(folderKey);
			var rank = names?.FindIndex(name => string.Equals(name, Path.GetFileName(key), StringComparison.OrdinalIgnoreCase)) ?? -1;

			if (rank < 0) {
				rank = int.MaxValue;
			}

			if (!best.TryGetValue(folderKey, out var have) || rank < have.Rank || (rank == have.Rank && string.CompareOrdinal(key, have.Key) < 0)) {
				best[folderKey] = (rank, key, spec);
			}
		}

		return best.ToDictionary(pair => pair.Key, pair => pair.Value.Spec, StringComparer.OrdinalIgnoreCase);
	}

	// The picture for an Image: from the file, and - where the file Uri doesn't draw - once from its bytes, which
	// replace gets (on the UI thread). status hears what became of it ("opened 128x128", "failed: ..."). Call on the UI thread.
	public static ImageSource? Open(string path, Action<ImageSource> replace, Action<string>? status = null) {
		try {
			var bitmap = new BitmapImage(new Uri(path));
			bitmap.ImageOpened += (_, _) => status?.Invoke($"opened {bitmap.PixelWidth}x{bitmap.PixelHeight}");

			bitmap.ImageFailed += (_, e) => {
				status?.Invoke($"file failed ({e.ErrorMessage}), reading the bytes");
				ReadBytesAsync(path, replace, status).ContinueWith(_ => { }, TaskScheduler.Default);
			};

			return bitmap;
		}
		catch (UriFormatException) {
			status?.Invoke("failed: not a usable path");
			return null;
		}
	}

	private static async Task ReadBytesAsync(string path, Action<ImageSource> replace, Action<string>? status) {
		try {
			var bytes = await File.ReadAllBytesAsync(path);
			var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();

			using (var writer = new Windows.Storage.Streams.DataWriter(stream)) {
				writer.WriteBytes(bytes);
				await writer.StoreAsync();
				writer.DetachStream();
			}

			stream.Seek(0);
			var bitmap = new BitmapImage();
			await bitmap.SetSourceAsync(stream);
			replace(bitmap);
			status?.Invoke($"opened from bytes {bitmap.PixelWidth}x{bitmap.PixelHeight}");
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			// No picture: the plain tile (or the normal folder icon) stays.
			status?.Invoke($"failed: {exception.Message}");
		}
	}
}
