#if ANDROID
using System.Runtime.Versioning;
using Android.Content;
using Android.Graphics;
using Android.OS;

namespace LeXtudio.UI.Hosting;

/// <summary>
/// The clipboard of Android, which gives it only to the program in front. The description of a clip, unlike the clip itself, shows no
/// "pasted from your clipboard" notice.
/// </summary>
internal sealed class AndroidClipboard : IClipboardBackend
{
    private const string Mark = "LeXtudio.UI.DataTransfer.Copy";
    // ClipDescription.EXTRA_IS_SENSITIVE, a constant from Android 13 on; keyboards of older versions know it too.
    private const string Sensitive = "android.content.extra.IS_SENSITIVE";

    private readonly Lock _lock = new();
    private ClipboardCopy? _copy;
    private string? _copyMark;
    private Contents? _contents;
    private Action? _changed;

    internal static AndroidClipboard Instance { get; } = new();

    public ClipboardFeatures Features => ClipboardFeatures.ReadAnytime | ClipboardFeatures.ReportsChanges | ClipboardFeatures.MarksSensitive;

    // A picture or a file travels as the address of a content provider, which is part of an application's manifest.
    public bool CanTake(string type) => type is ClipboardFormats.Text or ClipboardFormats.Html;

    private static ClipboardManager? Manager => (ClipboardManager?)Application.Context.GetSystemService(Context.ClipboardService);

    public void Watch(Action? changed)
    {
        if (Manager is not { } manager)
        {
            return;
        }

        lock (_lock)
        {
            if (_changed is null && changed is not null)
            {
                manager.PrimaryClipChanged += OnChanged;
            }
            else if (_changed is not null && changed is null)
            {
                manager.PrimaryClipChanged -= OnChanged;
            }

            _changed = changed;
        }
    }

    private void OnChanged(object? sender, EventArgs e) => Volatile.Read(ref _changed)?.Invoke();

    public bool TrySet(ClipboardCopy copy)
    {
        if (Manager is not { } manager)
        {
            return false;
        }

        string? text = ClipboardFormats.DecodeText(copy.Read(ClipboardFormats.Text));
        string mark = Guid.NewGuid().ToString("N");
        // Other programs get an empty text for what they could not use, so what was there before is replaced.
        ClipData clip = ClipboardFormats.DecodeText(copy.Read(ClipboardFormats.Html)) is { } html
            ? ClipData.NewHtmlText(null, text ?? string.Empty, html)!
            : ClipData.NewPlainText(null, text ?? string.Empty)!;
        var extras = new PersistableBundle();
        extras.PutString(Mark, mark);
        if (copy.IsSensitive)
        {
            extras.PutBoolean(Sensitive, true);
        }

        clip.Description!.Extras = extras;
        bool isEmpty = copy.Data.Count == 0 && copy.Source is null;
        if (isEmpty && OperatingSystem.IsAndroidVersionAtLeast(28))
        {
            manager.ClearPrimaryClip();
        }
        else
        {
            manager.PrimaryClip = clip;
        }

        lock (_lock)
        {
            (_copy, _copyMark, _contents) = (isEmpty ? null : copy, mark, null);
        }

        return true;
    }

    public bool TryGet(out IClipboardContents? contents)
    {
        contents = null;
        if (Manager is not { } manager)
        {
            return false;
        }

        // Null when nothing is there, and also while another program is in front.
        if (manager.PrimaryClipDescription is not { } description)
        {
            return true;
        }

        lock (_lock)
        {
            if (_copy is not null && description.Extras?.GetString(Mark) == _copyMark)
            {
                contents = _copy;
                return true;
            }

            if (_contents?.Timestamp != description.Timestamp)
            {
                _contents = new Contents(description.Timestamp, ReadTypes(description));
            }

            contents = _contents.Types.Count > 0 ? _contents : null;
            return true;
        }
    }

    private static HashSet<string> ReadTypes(ClipDescription description)
    {
        var types = new HashSet<string>(StringComparer.Ordinal);
        if (description.HasMimeType("text/*"))
        {
            types.Add(ClipboardFormats.Text);
        }

        if (description.HasMimeType(ClipDescription.MimetypeTextHtml))
        {
            types.Add(ClipboardFormats.Html);
        }

        if (description.HasMimeType("image/*"))
        {
            types.Add(ClipboardFormats.Png);
        }

        if (description.Extras?.GetBoolean(Sensitive) == true)
        {
            types.Add(ClipboardFormats.Secret);
        }

        return types;
    }

    private static byte[]? ReadPicture(Android.Net.Uri? uri)
    {
        if (uri is null)
        {
            return null;
        }

        try
        {
            using Stream? stream = Application.Context.ContentResolver?.OpenInputStream(uri);
            using Bitmap? picture = stream is null ? null : BitmapFactory.DecodeStream(stream);
            if (picture is null)
            {
                return null;
            }

            using var png = new MemoryStream();
            return picture.Compress(Bitmap.CompressFormat.Png!, 100, png) ? png.ToArray() : null;
        }
        catch (Exception exception) when (exception is Java.IO.IOException or Java.Lang.SecurityException or IOException)
        {
            // The program that copied it no longer gives it.
            return null;
        }
    }

    private sealed class Contents(long timestamp, HashSet<string> types) : IClipboardContents
    {
        internal long Timestamp => timestamp;

        public IReadOnlyCollection<string> Types => types;

        public byte[]? Read(string type)
        {
            if (!types.Contains(type) || Manager?.PrimaryClip is not { ItemCount: > 0 } clip ||
                clip.Description?.Timestamp != timestamp || clip.GetItemAt(0) is not { } item)
            {
                return null;
            }

            string? text = type switch
            {
                ClipboardFormats.Text => item.CoerceToText(Application.Context),
                ClipboardFormats.Html => item.HtmlText,
                _ => null,
            };
            return type == ClipboardFormats.Png ? ReadPicture(item.Uri) : text is null ? null : ClipboardFormats.EncodeText(text);
        }
    }
}
#endif
