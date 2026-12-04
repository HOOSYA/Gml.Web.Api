using System.Collections.Concurrent;
using System.IO.Compression;
using Gml.Dto.Marketplace;
using Newtonsoft.Json;

namespace Gml.Web.Api.Core.Services;

public class PluginsService
{
    private readonly PluginAssemblyManager _pluginsManager;
    private DirectoryInfo _pluginsDirectory;
    private ConcurrentDictionary<string, ProductReadDto> _products = new();
    public IReadOnlyDictionary<string, ProductReadDto> Products => _products.AsReadOnly();

    public PluginsService(PluginAssemblyManager pluginsManager)
    {
        _pluginsManager = pluginsManager;
        // next to the application, not next to the dotnet host: that folder is read only in the container
        var configured = Environment.GetEnvironmentVariable("PLUGINS_PATH");

        _pluginsDirectory = new(string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(AppContext.BaseDirectory, "plugins")
            : configured);
    }

    // archives only: nothing here is loaded until it is installed
    private DirectoryInfo CatalogDirectory => new(Path.Combine(_pluginsDirectory.FullName, "_catalog"));

    private FileInfo CatalogFile(Guid id) => new(Path.Combine(CatalogDirectory.FullName, $"{id}.zip"));

    /// <summary>
    /// Adds a module archive to the catalog: product.json in the root, backend/*.dll, frontend/*.js.
    /// A new archive with the same Id replaces the old one. Returns an error message, or null.
    /// </summary>
    public async Task<string?> AddToCatalog(Stream archiveStream)
    {
        using var buffer = new MemoryStream();
        await archiveStream.CopyToAsync(buffer);
        buffer.Position = 0;

        var (product, error) = ReadManifest(buffer);

        if (product is null)
            return error;

        CatalogDirectory.Create();
        await File.WriteAllBytesAsync(CatalogFile(product.Id).FullName, buffer.ToArray());

        return null;
    }

    public IReadOnlyList<ProductReadDto> GetCatalog()
    {
        if (!CatalogDirectory.Exists)
            return [];

        return CatalogDirectory.GetFiles("*.zip")
            .Select(file =>
            {
                using var stream = file.OpenRead();
                return ReadManifest(stream).Product;
            })
            .Where(product => product is not null)
            .Select(product => product!)
            .OrderBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public bool RemoveFromCatalog(Guid id)
    {
        var file = CatalogFile(id);

        if (!file.Exists)
            return false;

        file.Delete();
        return true;
    }

    /// <summary>Installs a module from the catalog. The DLLs run inside the API process.</summary>
    public async Task<string?> Install(Guid id)
    {
        var file = CatalogFile(id);

        if (!file.Exists)
            return "Модуля нет в каталоге";

        if (_products.ContainsKey(id.ToString()))
            return "Этот модуль уже установлен, сначала удалите его";

        await using var stream = file.OpenRead();
        var (product, error) = ReadManifest(stream);

        if (product is null)
            return error;

        var pluginDirectory = new DirectoryInfo(Path.Combine(_pluginsDirectory.FullName, id.ToString()));

        if (pluginDirectory.Exists)
            pluginDirectory.Delete(true);

        pluginDirectory.Create();

        stream.Position = 0;
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
        {
            // ExtractToDirectory rejects entries that would land outside the directory
            archive.ExtractToDirectory(pluginDirectory.FullName, true);
        }

        // the list of installed modules is restored from this file on start
        await File.WriteAllTextAsync(Path.Combine(pluginDirectory.FullName, "product.json"),
            JsonConvert.SerializeObject(product, Formatting.Indented));

        _products.TryAdd(product.Id.ToString(), product);

        var assemblyDirectory = new DirectoryInfo(Path.Combine(pluginDirectory.FullName, "backend"));

        if (assemblyDirectory.Exists)
        {
            foreach (var dll in assemblyDirectory.GetFiles("*.dll"))
                _pluginsManager.LoadPlugin(dll.FullName);
        }

        return null;
    }

    private static (ProductReadDto? Product, string? Error) ReadManifest(Stream stream)
    {
        try
        {
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, true);

            var manifest = archive.GetEntry("product.json");

            if (manifest is null)
                return (null, "В корне архива нет product.json");

            using var reader = new StreamReader(manifest.Open());
            var product = JsonConvert.DeserializeObject<ProductReadDto>(reader.ReadToEnd());

            if (product is null || product.Id == Guid.Empty || string.IsNullOrWhiteSpace(product.Name))
                return (null, "В product.json нужны поля Id (GUID) и Name");

            product.Description ??= string.Empty;
            product.Categories ??= [];

            return (product, null);
        }
        catch (InvalidDataException)
        {
            return (null, "Файл не является корректным ZIP-архивом");
        }
        catch (JsonException)
        {
            return (null, "Не удалось прочитать product.json");
        }
    }

    public async Task<bool> RemovePlugin(Guid id)
    {
        _products.TryRemove(id.ToString(), out _);
        var pluginDirectory = new DirectoryInfo(Path.Combine(_pluginsDirectory.FullName, id.ToString()));

        // Создаем временную директорию для бэкапа
        var backupDir = new DirectoryInfo(Path.Combine(_pluginsDirectory.FullName, $"{id}_backup"));
        var jsonFiles = pluginDirectory.Exists
            ? pluginDirectory.GetFiles("product.json", SearchOption.AllDirectories)
            : [];

        // Копируем product.json файлы во временную директорию
        if (jsonFiles.Length > 0 && !backupDir.Exists)
        {
            backupDir.Create();
            foreach(var file in jsonFiles)
            {
                file.CopyTo(Path.Combine(backupDir.FullName, file.Name));
            }
        }

        // Находим файлы только в директории плагина, а не во всех плагинах
        var dlls = pluginDirectory.Exists
            ? pluginDirectory.GetFiles("*.dll", SearchOption.AllDirectories)
            : [];

        // Выгружаем каждую сборку плагина
        foreach (var dll in dlls)
        {
            _pluginsManager.UnloadPlugin(dll.FullName);
        }

        // Даем немного времени на выгрузку сборок
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        bool deleteFailed = false;
        // Удаляем директорию плагина только после выгрузки сборок
        if (pluginDirectory.Exists)
        {
            for (int i = 0; i < 10; i++)
            {
                try
                {
                    pluginDirectory.Delete(true);
                    deleteFailed = false;
                    break;
                }
                catch (IOException ex) when (ex.Message.Contains("используется") || ex.Message.Contains("being used"))
                {
                    // Если файлы все еще заблокированы, ждем немного и пробуем снова
                    await Task.Delay(500);
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    if (i == 9)
                    {
                        deleteFailed = true;
                        throw;
                    }
                }
                catch (UnauthorizedAccessException)
                {
                    // Если нет прав доступа, делаем еще одну попытку после сборки мусора
                    await Task.Delay(100);
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    if (i == 9)
                    {
                        deleteFailed = true;
                    }
                }
            }
        }

        // Восстанавливаем из бэкапа если удаление не удалось
        if (deleteFailed && backupDir.Exists)
        {
            if (!pluginDirectory.Exists)
                pluginDirectory.Create();

            foreach(var file in backupDir.GetFiles())
            {
                file.CopyTo(Path.Combine(pluginDirectory.FullName, file.Name), true);
            }
        }

        // Удаляем временную директорию
        if (backupDir.Exists)
            backupDir.Delete(true);

        return !deleteFailed;
    }

    public void RestorePlugins()
    {
        try
        {

            if (!_pluginsDirectory.Exists)
                _pluginsDirectory.Create();

            var dlls = _pluginsDirectory.GetFiles("*.dll", SearchOption.AllDirectories);
            var jsonFiles = _pluginsDirectory.GetFiles("product.json", SearchOption.AllDirectories);

            var pluginConfigs = jsonFiles
                .Select(file => JsonConvert.DeserializeObject<ProductReadDto>(File.ReadAllText(file.FullName))!);

            foreach (var pluginConfig in pluginConfigs)
            {
                _products.TryAdd(pluginConfig.Id.ToString(), pluginConfig);
            }

            foreach (var dll in dlls)
            {
                _pluginsManager.LoadPlugin(dll.FullName);
            }

            Console.WriteLine($"{dlls.Length} plugins installed");
        }
        catch (UnauthorizedAccessException exception)
        {
            Console.WriteLine(exception);
        }
    }

    public Stream? GetFrontendPluginContent(ProductReadDto plugin)
    {

        var pluginDirectory = new DirectoryInfo(Path.Combine(_pluginsDirectory.FullName, plugin.Id.ToString()));
        var frontendFile = new FileInfo(Path.Combine(pluginDirectory.FullName, "frontend", "main.js"));

        return frontendFile.Exists
            ? File.OpenRead(Path.Combine(pluginDirectory.FullName, "frontend", "main.js"))
            : null;
    }

    public enum PluginPlace
    {
        AfterLoginForm = 0
    }

    public async Task<IEnumerable<string>> GetPlugins(PluginPlace place)
    {
        var fileName = place + ".js";

        return _products.Values.Where(plugin =>
        {
            var pluginDirectory = new DirectoryInfo(Path.Combine(_pluginsDirectory.FullName, plugin.Id.ToString()));
            var frontendFile = new FileInfo(Path.Combine(pluginDirectory.FullName, "frontend", fileName));
            return frontendFile.Exists;
        }).Select(plugin =>
        {
            var pluginDirectory = new DirectoryInfo(Path.Combine(_pluginsDirectory.FullName, plugin.Id.ToString()));
            var frontendFile = new FileInfo(Path.Combine(pluginDirectory.FullName, "frontend", fileName));
            return File.ReadAllText(frontendFile.FullName);
        });
    }
}
