using Avalonia.Platform.Storage;

namespace Microsoft.Win32
{

public abstract class FileDialog
{
    public string FileName { get; set; } = "";
    public string[] FileNames { get; protected set; } = [];
    public string Filter { get; set; } = "";
    public string Title { get; set; } = "";
    public string DefaultExt { get; set; } = "";
    public bool Multiselect { get; set; }
    protected abstract bool IsSave { get; }

    public bool? ShowDialog() => ShowDialog(System.Windows.Application.Current?.Windows.FirstOrDefault(w => w.IsActive)
        ?? System.Windows.Application.Current?.Windows.FirstOrDefault());

    public bool? ShowDialog(System.Windows.Window? owner)
    {
        owner ??= System.Windows.Application.Current?.Windows.FirstOrDefault();
        if (owner == null) return false;
        var types = new List<FilePickerFileType>();
        var parts = Filter.Split('|');
        for (int i = 0; i + 1 < parts.Length; i += 2)
            types.Add(new FilePickerFileType(parts[i]) { Patterns = parts[i + 1].Split(';') });

        var frame = new System.Windows.Threading.DispatcherFrame();
        bool result = false;
        async Task Run()
        {
            try
            {
                var storage = owner.Native.StorageProvider;
                if (IsSave)
                {
                    var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
                    {
                        Title = string.IsNullOrEmpty(Title) ? null : Title,
                        SuggestedFileName = Path.GetFileName(FileName),
                        FileTypeChoices = types,
                        DefaultExtension = string.IsNullOrEmpty(DefaultExt) ? Path.GetExtension(FileName).TrimStart('.') : DefaultExt
                    });
                    if (file != null)
                    {
                        FileName = file.TryGetLocalPath() ?? file.Path.LocalPath;
                        FileNames = [FileName];
                        result = true;
                    }
                }
                else
                {
                    var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
                    {
                        Title = string.IsNullOrEmpty(Title) ? null : Title,
                        AllowMultiple = Multiselect,
                        FileTypeFilter = types
                    });
                    if (files.Count > 0)
                    {
                        FileNames = files.Select(f => f.TryGetLocalPath() ?? f.Path.LocalPath).ToArray();
                        FileName = FileNames[0];
                        result = true;
                    }
                }
            }
            finally { frame.Continue = false; }
        }
        _ = Run();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        return result;
    }
}

public sealed class SaveFileDialog : FileDialog { protected override bool IsSave => true; }
public sealed class OpenFileDialog : FileDialog { protected override bool IsSave => false; }

}

namespace System.Windows.Media.Media3D
{
    public abstract class Visual3D : System.Windows.DependencyObject { }
}

namespace System.Windows
{
    public class FrameworkContentElement : DependencyObject
    {
        public object? DataContext { get; set; }
    }
}
