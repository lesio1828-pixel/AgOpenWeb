using System.IO;
using System.Text;
using Android.Content;
using Android.Database;
using Android.OS;

namespace AgroChem.Android;

[global::Android.Runtime.Register("com/agrochem/gps/AgroChemFileProvider", DoNotGenerateAcw = true)]
public sealed class AgroChemFileProvider : ContentProvider
{
    public override bool OnCreate() => true;

    public override ParcelFileDescriptor? OpenFile(global::Android.Net.Uri? uri, string? mode)
    {
        if (uri == null || mode != "r") throw new FileNotFoundException();
        var token = uri.LastPathSegment ?? throw new FileNotFoundException();
        var encoded = token.Replace('-', '+').Replace('_', '/').PadRight((token.Length + 3) / 4 * 4, '=');
        var relative = Encoding.UTF8.GetString(Convert.FromBase64String(encoded)).Replace('/', Path.DirectorySeparatorChar);
        var root = Path.GetFullPath(Path.Combine(Context!.FilesDir!.AbsolutePath, "AgroChem", "mrirw-labels"));
        var file = Path.GetFullPath(Path.Combine(root, relative));
        if (!file.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !File.Exists(file))
            throw new FileNotFoundException("Nie znaleziono etykiety.");
        return ParcelFileDescriptor.Open(new Java.IO.File(file), ParcelFileMode.ReadOnly);
    }

    public override string? GetType(global::Android.Net.Uri? uri)
    {
        var token = uri?.LastPathSegment ?? "";
        try
        {
            var encoded = token.Replace('-', '+').Replace('_', '/').PadRight((token.Length + 3) / 4 * 4, '=');
            var relative = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
            return Path.GetExtension(relative).ToLowerInvariant() switch
            {
                ".pdf" => "application/pdf",
                ".doc" => "application/msword",
                ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                _ => null
            };
        }
        catch { return null; }
    }

    public override ICursor? Query(global::Android.Net.Uri? uri, string[]? projection, string? selection, string[]? selectionArgs, string? sortOrder) => null;
    public override global::Android.Net.Uri? Insert(global::Android.Net.Uri? uri, ContentValues? values) => throw new NotSupportedException();
    public override int Delete(global::Android.Net.Uri? uri, string? selection, string[]? selectionArgs) => throw new NotSupportedException();
    public override int Update(global::Android.Net.Uri? uri, ContentValues? values, string? selection, string[]? selectionArgs) => throw new NotSupportedException();
}
