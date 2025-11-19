using NuGet.Common;
using NuGet.Configuration;
using NuGet.Frameworks;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;
using NuGet.Versioning;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using TheTechIdea.Beep.Logger;
using TheTechIdea.Beep.Tools.PluginSystem.Interfaces;

namespace Beep.Nugget.Engine
{
    public class NuggetDependencyInfo
    {
        public string PackageId { get; set; }
        public NuGetVersion Version { get; set; }
        public List<NuggetDependencyInfo> Dependencies { get; set; } = new List<NuggetDependencyInfo>();
        public string PackagePath { get; set; }
    }
    // ... (INuggetPlugin and LoadedNugget remain the same) ...
    public interface INuggetPlugin
    {
        string Id { get; }
        string Name { get; }
        string Version { get; }
        string Description { get; }
        bool Initialize();
        bool Start();
        bool Stop();
    }
    public class LoadedNugget
    {
        public string PackageId { get; set; }
        public string PackagePath { get; set; }
        public List<Assembly> Assemblies { get; set; } = new();
        public List<INuggetPlugin> Plugins { get; set; } = new();
        public DateTime LoadedAt { get; set; } = DateTime.UtcNow;
        public bool IsActive { get; set; } = true;
    }
    public class NuggetManager : IDisposable
    {
        #region Fields
        private readonly string _repositoryUrl;
        private readonly SourceCacheContext _sourceCacheContext;
        private readonly ILogger _logger;
        private readonly PackageSource _packageSource;
        private readonly NuGetFramework _runtimeFramework;
        private readonly DatabaseNuggetsCatalog _databaseCatalog;
        private ISharedContextManager _sharedContextManager;
        private readonly string _companyName;
        private readonly Dictionary<string, NuggetDependencyInfo> _dependencyGraph = new Dictionary<string, NuggetDependencyInfo>();

        /// <summary>
        /// Gets the collection of nugget definitions.
        /// </summary>
        public ObservableCollection<NuggetDefinition> Definitions { get; private set; }

        private readonly Dictionary<string, string> _packageToNuggetMapping = new();
        private readonly Dictionary<string, INuggetPlugin> _loadedPlugins = new();
        private bool _disposed = false;
        #endregion

        #region Events
        public event EventHandler<LoadedNugget> NuggetLoaded;
        public event EventHandler<string> NuggetUnloaded;
        public event EventHandler<(string PackageId, Exception Error)> NuggetError;
        #endregion

        #region Constructor
        /// <summary>
        /// Initializes a new instance of the <see cref="NuggetManager"/> class.
        /// </summary>
        /// <param name="sharedContextManager">The shared context manager for assembly isolation.</param>
        /// <param name="repositoryUrl">The URL of the NuGet repository.</param>
        /// <param name="companyName">The name of the company for package filtering.</param>
        public NuggetManager(ISharedContextManager sharedContextManager, string repositoryUrl = "https://api.nuget.org/v3/index.json", string companyName = "TheTechIdea")
        {
            _repositoryUrl = repositoryUrl;
            _companyName = companyName;
            _sourceCacheContext = new SourceCacheContext();
            _logger = NullLogger.Instance;
            _packageSource = new PackageSource(_repositoryUrl);
            _runtimeFramework = NuGetFramework.Parse(GetRuntimeFramework());
            Definitions = new ObservableCollection<NuggetDefinition>();
            _databaseCatalog = new DatabaseNuggetsCatalog();
            _sharedContextManager = sharedContextManager ?? throw new ArgumentNullException(nameof(sharedContextManager), "SharedContextManager is required.");
            _sharedContextManager.NuggetLoaded += OnSharedContextNuggetLoaded;
            _sharedContextManager.NuggetUnloaded += OnSharedContextNuggetUnloaded;
        }
        #endregion

        #region SharedContextManager Integration
        /// <summary>
        /// Gets the integrated SharedContextManager instance.
        /// </summary>
        public ISharedContextManager GetSharedContextManager()
        {
            return _sharedContextManager;
        }

        /// <summary>
        /// Replaces the current SharedContextManager with a new one.
        /// </summary>
        public void ReplaceSharedContextManager(ISharedContextManager newSharedContextManager)
        {
            if (newSharedContextManager == null)
            {
                throw new ArgumentNullException(nameof(newSharedContextManager));
            }

            if (_sharedContextManager != null)
            {
                _sharedContextManager.NuggetLoaded -= OnSharedContextNuggetLoaded;
                _sharedContextManager.NuggetUnloaded -= OnSharedContextNuggetUnloaded;
            }

            _packageToNuggetMapping.Clear();
            _loadedPlugins.Clear();

            _sharedContextManager = newSharedContextManager;
            _sharedContextManager.NuggetLoaded += OnSharedContextNuggetLoaded;
            _sharedContextManager.NuggetUnloaded += OnSharedContextNuggetUnloaded;
        }
        #endregion

        #region NuGet Package Operations
        /// <summary>
        /// Searches for NuGet packages in the repository.
        /// </summary>
        public async Task<IEnumerable<IPackageSearchMetadata>> SearchPackagesAsync(string searchTerm, int take = 10)
        {
            var repository = Repository.Factory.GetCoreV3(_repositoryUrl);
            var resource = await repository.GetResourceAsync<PackageSearchResource>();
            var searchFilter = new SearchFilter(includePrerelease: false);
            return await resource.SearchAsync(searchTerm, searchFilter, skip: 0, take: take, log: _logger, cancellationToken: CancellationToken.None);
        }

        /// <summary>
        /// Downloads a NuGet package by ID and version and returns its dependencies.
        /// </summary>
        public async Task<(string packagePath, IEnumerable<PackageDependency> dependencies, NuGetVersion version)> DownloadNuGetAsync(string packageId, string version = "latest")
        {
            try
            {
                if (!await IsCompanyPackage(packageId))
                {
                    throw new InvalidOperationException($"Package {packageId} is not a valid company package.");
                }

                var repository = Repository.Factory.GetCoreV3(_repositoryUrl);
                var resource = await repository.GetResourceAsync<FindPackageByIdResource>();

                var versions = await resource.GetAllVersionsAsync(packageId, _sourceCacheContext, _logger, CancellationToken.None);
                NuGetVersion nuGetVersion = (version.ToLower() == "latest")
                    ? versions.Max()
                    : NuGetVersion.Parse(version);

                if (nuGetVersion == null)
                {
                    throw new Exception($"Could not find version '{version}' for package {packageId}.");
                }

                var tempFolder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
                Directory.CreateDirectory(tempFolder);
                var packagePath = Path.Combine(tempFolder, $"{packageId}.{nuGetVersion}.nupkg");

                using (var packageStream = new FileStream(packagePath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    if (!await resource.CopyNupkgToStreamAsync(packageId, nuGetVersion, packageStream, _sourceCacheContext, _logger, CancellationToken.None))
                    {
                        throw new Exception($"Failed to download the NuGet package: {packageId} (v{nuGetVersion})");
                    }
                }
                _logger.LogInformation($"Successfully downloaded package: {packageId} (v{nuGetVersion})");

                using var packageReader = new PackageArchiveReader(packagePath);
                var nuspecReader = await packageReader.GetNuspecReaderAsync(CancellationToken.None);
                var dependencyGroup = new FrameworkReducer().GetNearest(
                    _runtimeFramework,
                    nuspecReader.GetDependencyGroups().Select(dg => dg.TargetFramework)
                );

                var dependencies = nuspecReader.GetDependencyGroups()
                    .FirstOrDefault(dg => dg.TargetFramework.Equals(dependencyGroup))
                    ?.Packages ?? Enumerable.Empty<PackageDependency>();

                return (packagePath, dependencies, nuGetVersion);
            }
            catch (Exception ex)
            {
                _logger.LogError($"Error downloading package {packageId}: {ex.Message}");
                throw;
            }
        }
        private async Task<NuggetDependencyInfo> DownloadNuggetWithDependenciesAsync(string packageId, string version, Dictionary<string, NuggetDependencyInfo> downloadedPackages)
        {
            if (downloadedPackages.TryGetValue(packageId, out var existingNode))
            {
                return existingNode;
            }

            var (packagePath, dependencies, nuGetVersion) = await DownloadNuGetAsync(packageId, version);

            var dependencyInfo = new NuggetDependencyInfo
            {
                PackageId = packageId,
                Version = nuGetVersion,
                PackagePath = packagePath
            };

            downloadedPackages[packageId] = dependencyInfo;

            foreach (var dependency in dependencies)
            {
                var dependencyVersion = dependency.VersionRange.MinVersion.ToNormalizedString();
                var dependencyNode = await DownloadNuggetWithDependenciesAsync(dependency.Id, dependencyVersion, downloadedPackages);
                dependencyInfo.Dependencies.Add(dependencyNode);
            }

            return dependencyInfo;
        }

        /// <summary>
        /// Downloads and loads a nugget package with plugin discovery.
        /// </summary>
        public async Task<LoadedNugget> InstallAndLoadNuggetAsync(string packageId, string version = "latest")
        {
            var downloadedPackages = new Dictionary<string, NuggetDependencyInfo>();
            var dependencyRoot = await DownloadNuggetWithDependenciesAsync(packageId, version, downloadedPackages);

            _dependencyGraph[packageId] = dependencyRoot;

            var allPackagePaths = new List<string>();
            GetAllPackagePaths(dependencyRoot, allPackagePaths);

            return await LoadNuggetAsync(allPackagePaths, packageId);
        }

        private void GetAllPackagePaths(NuggetDependencyInfo node, List<string> allPackagePaths)
        {
            if (node == null) return;
            allPackagePaths.Add(node.PackagePath);
            foreach (var dependency in node.Dependencies)
            {
                GetAllPackagePaths(dependency, allPackagePaths);
            }
        }
        /// <summary>
        /// Retrieves company nuggets from the repository.
        /// </summary>
        public async Task RetrieveCompanyNuggetsAsync(string projectPath, string searchTerm = "")
        {
            var repository = Repository.Factory.GetCoreV3(_repositoryUrl);
            var resource = await repository.GetResourceAsync<PackageSearchResource>();
            var searchFilter = new SearchFilter(includePrerelease: false);
            var results = await resource.SearchAsync(searchTerm, searchFilter, 0, 50, _logger, CancellationToken.None);

            foreach (var package in results)
            {
                if (await IsCompanyPackage(package.Identity.Id))
                {
                    Definitions.Add(new NuggetDefinition
                    {
                        NuggetName = package.Identity.Id,
                        Name = package.Title,
                        Description = package.Description,
                        Version = package.Identity.Version.ToString(),
                        Author = package.Authors,
                        Installed = IsPackageInstalledInProjectAssetsJson(projectPath, package.Identity.Id, package.Identity.Version.ToString())
                    });
                }
            }
        }
        #endregion

        #region Assembly Loading and Plugin Management
        /// <summary>
        /// Loads a nugget package and discovers plugins.
        /// </summary>
        public async Task<LoadedNugget> LoadNuggetAsync(IEnumerable<string> packagePaths, string packageId)
        {
            if (packagePaths == null || !packagePaths.Any())
            {
                throw new ArgumentException("Package paths cannot be null or empty.", nameof(packagePaths));
            }
            if (string.IsNullOrEmpty(packageId))
            {
                throw new ArgumentException("Package ID cannot be null or empty.", nameof(packageId));
            }
            if (_packageToNuggetMapping.ContainsKey(packageId))
            {
                throw new InvalidOperationException($"Nugget '{packageId}' is already loaded.");
            }

            var extractPath = Path.Combine(Path.GetTempPath(), $"{packageId}_{Guid.NewGuid()}");
            try
            {
                Directory.CreateDirectory(extractPath);
                foreach (var packagePath in packagePaths)
                {
                    await ExtractPackageFiles(packagePath, extractPath);
                }

                var assemblyPaths = Directory.GetFiles(extractPath, "*.dll", SearchOption.AllDirectories);
                if (!assemblyPaths.Any())
                {
                    throw new FileNotFoundException($"No assemblies found in the extracted package folders for nugget '{packageId}'.");
                }

                var nuggetId = $"NuggetManager_{packageId}_{DateTime.UtcNow.Ticks}";
                var nuggetInfo = await _sharedContextManager.LoadNuggetAsync(extractPath, nuggetId);

                if (nuggetInfo != null)
                {
                    _packageToNuggetMapping[packageId] = nuggetId;
                    _ = Task.Run(() => CleanupExtractedFiles(extractPath));

                    var loadedNugget = new LoadedNugget
                    {
                        PackageId = packageId,
                        PackagePath = string.Join(";", packagePaths),
                        Assemblies = nuggetInfo.LoadedAssemblies,
                        LoadedAt = DateTime.UtcNow,
                        IsActive = true,
                        Plugins = DiscoverNuggetPluginsFromAssemblies(nuggetInfo.LoadedAssemblies, nuggetId)
                    };

                    foreach (var plugin in loadedNugget.Plugins)
                    {
                        _loadedPlugins[plugin.Id] = plugin;
                    }
                    var definition = Definitions.FirstOrDefault(d => d.NuggetName == packageId);
                    if (definition != null)
                    {
                        definition.Installed = true;
                    }

                    NuggetLoaded?.Invoke(this, loadedNugget);
                    return loadedNugget;
                }
                throw new Exception($"SharedContextManager failed to load nugget '{packageId}'.");
            }
            catch (Exception ex)
            {
                NuggetError?.Invoke(this, (packageId, ex));
                if (Directory.Exists(extractPath))
                {
                    Directory.Delete(extractPath, true);
                }
                throw;
            }
        }

        private bool IsDependency(NuggetDependencyInfo node, string targetPackageId)
        {
            if (node == null)
            {
                return false;
            }

            foreach (var dependency in node.Dependencies)
            {
                if (dependency.PackageId.Equals(targetPackageId, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                if (IsDependency(dependency, targetPackageId))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Unloads a nugget.
        /// </summary>
        public bool UnloadNugget(string packageId)
        {
            foreach (var entry in _dependencyGraph)
            {
                if (entry.Key.Equals(packageId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (IsDependency(entry.Value, packageId))
                {
                    _logger.LogWarning($"Cannot unload nugget '{packageId}' because it is a dependency of '{entry.Key}'.");
                    return false;
                }
            }

            if (!_packageToNuggetMapping.TryGetValue(packageId, out var nuggetId))
            {
                _logger.LogWarning($"Cannot unload nugget '{packageId}' - not found in tracking.");
                return false;
            }

            try
            {
                foreach (var plugin in _loadedPlugins.Where(kvp => kvp.Key.StartsWith(nuggetId)).Select(kvp => kvp.Value).ToList())
                {
                    try
                    {
                        plugin.Stop();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError($"Error stopping nugget plugin {plugin.Id}: {ex.Message}");
                    }
                }

                if (_sharedContextManager.UnloadNugget(nuggetId))
                {
                    _packageToNuggetMapping.Remove(packageId);
                    _dependencyGraph.Remove(packageId);
                    var definition = Definitions.FirstOrDefault(d => d.NuggetName == packageId);
                    if (definition != null)
                    {
                        definition.Installed = false;
                    }
                    return true;
                }

                _logger.LogWarning($"SharedContextManager failed to unload nugget '{nuggetId}'.");
                return false;
            }
            catch (Exception ex)
            {
                NuggetError?.Invoke(this, (packageId, ex));
                return false;
            }
        }

        /// <summary>
        /// Gets all loaded nuggets.
        /// </summary>
        public IEnumerable<LoadedNugget> GetLoadedNuggets()
        {
            try
            {
                return _sharedContextManager.GetLoadedNuggets()
                    .Where(nuggetInfo => nuggetInfo.IsActive)
                    .Select(nuggetInfo => new LoadedNugget
                    {
                        PackageId = _packageToNuggetMapping.FirstOrDefault(kvp => kvp.Value == nuggetInfo.Id).Key ?? nuggetInfo.Name,
                        PackagePath = nuggetInfo.SourcePath,
                        Assemblies = nuggetInfo.LoadedAssemblies,
                        LoadedAt = nuggetInfo.LoadedAt,
                        IsActive = nuggetInfo.IsActive,
                        Plugins = _loadedPlugins.Where(p => p.Key.StartsWith(nuggetInfo.Id)).Select(p => p.Value).ToList()
                    }).ToList();
            }
            catch (Exception ex)
            {
                _logger.LogError($"Error getting loaded nuggets: {ex.Message}");
                return Enumerable.Empty<LoadedNugget>();
            }
        }

        /// <summary>
        /// Gets all discovered plugins.
        /// </summary>
        public IEnumerable<INuggetPlugin> GetPlugins()
        {
            return _loadedPlugins.Values.ToList();
        }

        /// <summary>
        /// Gets plugins of a specific type.
        /// </summary>
        public IEnumerable<T> GetPlugins<T>() where T : class, INuggetPlugin
        {
            return _loadedPlugins.Values.OfType<T>().ToList();
        }

        /// <summary>
        /// Gets a specific plugin by ID.
        /// </summary>
        public INuggetPlugin GetPlugin(string id)
        {
            return _loadedPlugins.TryGetValue(id, out var plugin) ? plugin : null;
        }
        #endregion

        #region Database Catalog Operations
        /// <summary>
        /// Gets the database nuggets catalog.
        /// </summary>
        public DatabaseNuggetsCatalog GetDatabaseCatalog()
        {
            return _databaseCatalog;
        }

        /// <summary>
        /// Gets all built-in database nuggets.
        /// </summary>
        public List<DatabaseNuggetDefinition> GetBuiltInDatabaseNuggets()
        {
            return _databaseCatalog.GetAllDatabaseNuggets().ToList();
        }
        #endregion

        #region Utility Methods
        /// <summary>
        /// Gets all nuggets (online + database catalog).
        /// </summary>
        public async Task<List<NuggetDefinition>> GetAllNuggetsAsync(bool includeBuiltInDatabases = true)
        {
            var allNuggets = new List<NuggetDefinition>(Definitions);
            if (includeBuiltInDatabases)
            {
                allNuggets.AddRange(GetBuiltInDatabaseNuggets().Cast<NuggetDefinition>());
            }
            return allNuggets;
        }

        /// <summary>
        /// Checks if a package is installed in project assets.
        /// </summary>
        public bool IsPackageInstalledInProjectAssetsJson(string projectDir, string packageId, string version)
        {
            string assetsFilePath = Path.Combine(projectDir, "obj", "project.assets.json");
            if (!File.Exists(assetsFilePath))
            {
                return false;
            }
            try
            {
                var assets = System.Text.Json.JsonDocument.Parse(File.ReadAllText(assetsFilePath));
                return assets.RootElement.TryGetProperty("libraries", out var libraries) &&
                       libraries.EnumerateObject().Any(dep => dep.Name.StartsWith(packageId, StringComparison.OrdinalIgnoreCase) &&
                                                             dep.Value.TryGetProperty("version", out var v) && v.GetString() == version);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Gets simple package names for backward compatibility.
        /// </summary>
        public IEnumerable<string> GetLoadedNuggetNames()
        {
            return _packageToNuggetMapping.Keys.ToList();
        }
        #endregion

        #region Private Helper Methods
        private async Task<bool> IsCompanyPackage(string packageId)
        {
            var repository = Repository.Factory.GetCoreV3(_repositoryUrl);
            var resource = await repository.GetResourceAsync<PackageMetadataResource>();
            var metadata = await resource.GetMetadataAsync(packageId, includePrerelease: false, includeUnlisted: false, _sourceCacheContext, _logger, CancellationToken.None);
            return metadata.Any(m => m.Authors.Contains(_companyName, StringComparison.OrdinalIgnoreCase));
        }

        private async Task ExtractPackageFiles(string packagePath, string extractPath)
        {
            using var packageReader = new PackageArchiveReader(packagePath);
            foreach (var file in await packageReader.GetFilesAsync(CancellationToken.None))
            {
                var dest = Path.Combine(extractPath, file);
                var destDir = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(destDir))
                {
                    Directory.CreateDirectory(destDir);
                }
                packageReader.ExtractFile(file, dest, new NullLogger());
            }
        }

        private async Task CleanupExtractedFiles(string extractPath)
        {
            for (int i = 0; i < 5; i++)
            {
                try
                {
                    await Task.Delay(100);
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    if (Directory.Exists(extractPath))
                    {
                        Directory.Delete(extractPath, true);
                    }
                    return;
                }
                catch (IOException)
                {
                    await Task.Delay(200);
                }
                catch
                {
                    break;
                }
            }
        }

        private string GetRuntimeFramework()
        {
            return Assembly.GetEntryAssembly()?.GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName ??
                   throw new Exception("Unable to determine the runtime framework.");
        }

        private string GetNuGetCompatibleFramework(string libFolderPath, string[] availableFrameworks)
        {
            var reducer = new FrameworkReducer();
            var compatibleFramework = reducer.GetNearest(
                _runtimeFramework,
                availableFrameworks.Select(f => NuGetFramework.Parse(f))
            );

            return compatibleFramework != null ? Path.Combine(libFolderPath, compatibleFramework.GetShortFolderName()) : null;
        }
        #endregion

        #region IDisposable
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!_disposed && disposing)
            {
                _sharedContextManager.NuggetLoaded -= OnSharedContextNuggetLoaded;
                _sharedContextManager.NuggetUnloaded -= OnSharedContextNuggetUnloaded;
                foreach (var packageId in _packageToNuggetMapping.Keys.ToList())
                {
                    try
                    {
                        UnloadNugget(packageId);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError($"Error unloading nugget {packageId} during disposal: {ex.Message}");
                    }
                }
                _sourceCacheContext?.Dispose();
                _disposed = true;
            }
        }
        #endregion

        #region Event Handlers
        private void OnSharedContextNuggetLoaded(object sender, INuggetEventArgs e)
        {
            var nuggetInfo = e.NuggetInfo;
            if (nuggetInfo == null || string.IsNullOrEmpty(nuggetInfo.Id))
            {
                return;
            }

            var packageId = _packageToNuggetMapping.FirstOrDefault(kvp => kvp.Value == nuggetInfo.Id).Key ?? nuggetInfo.Name;
            var loadedNugget = new LoadedNugget
            {
                PackageId = packageId,
                PackagePath = nuggetInfo.SourcePath,
                Assemblies = nuggetInfo.LoadedAssemblies,
                LoadedAt = nuggetInfo.LoadedAt,
                IsActive = nuggetInfo.IsActive,
                Plugins = DiscoverNuggetPluginsFromAssemblies(nuggetInfo.LoadedAssemblies, nuggetInfo.Id)
            };

            foreach (var plugin in loadedNugget.Plugins)
            {
                _loadedPlugins[plugin.Id] = plugin;
            }
            var definition = Definitions.FirstOrDefault(d => d.NuggetName == packageId);
            if (definition != null)
            {
                definition.Installed = true;
            }

            NuggetLoaded?.Invoke(this, loadedNugget);
        }

        private void OnSharedContextNuggetUnloaded(object sender, INuggetEventArgs e)
        {
            var nuggetInfo = e.NuggetInfo;
            if (nuggetInfo == null || string.IsNullOrEmpty(nuggetInfo.Id))
            {
                return;
            }

            var packageId = _packageToNuggetMapping.FirstOrDefault(kvp => kvp.Value == nuggetInfo.Id).Key ?? nuggetInfo.Name;
            foreach (var key in _loadedPlugins.Where(kvp => kvp.Key.StartsWith(nuggetInfo.Id)).Select(kvp => kvp.Key).ToList())
            {
                _loadedPlugins.Remove(key);
            }

            _packageToNuggetMapping.Remove(packageId);
            var definition = Definitions.FirstOrDefault(d => d.NuggetName == packageId);
            if (definition != null)
            {
                definition.Installed = false;
            }

            NuggetUnloaded?.Invoke(this, packageId);
        }

        private List<INuggetPlugin> DiscoverNuggetPluginsFromAssemblies(List<Assembly> assemblies, string nuggetId)
        {
            var plugins = new List<INuggetPlugin>();
            foreach (var assembly in assemblies)
            {
                try
                {
                    foreach (var type in assembly.GetTypes().Where(t => typeof(INuggetPlugin).IsAssignableFrom(t) && !t.IsInterface && !t.IsAbstract))
                    {
                        try
                        {
                            if (_sharedContextManager.CreateInstance(type.FullName, new object[0]) is INuggetPlugin plugin && plugin.Initialize())
                            {
                                plugin.Start();
                                plugins.Add(plugin);
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError($"Failed to create nugget plugin instance {type.FullName}: {ex.Message}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError($"Failed to scan assembly for plugins {assembly.FullName}: {ex.Message}");
                }
            }
            return plugins;
        }
        #endregion
    }
}
