
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;

namespace TheTechIdea.Beep.Tools.PluginSystem.Interfaces
{
    public interface INuggetInfo
    {
        string Id { get; }
        string Name { get; }
        List<Assembly> LoadedAssemblies { get; }
        DateTime LoadedAt { get; }
        bool IsActive { get; }
        string SourcePath { get; }
    }

    public interface INuggetEventArgs
    {
        INuggetInfo NuggetInfo { get; }
    }

    public interface ISharedContextManager
    {
        event EventHandler<INuggetEventArgs> NuggetLoaded;
        event EventHandler<INuggetEventArgs> NuggetUnloaded;

        Task<INuggetInfo> LoadNuggetAsync(string folderPath, string nuggetId);
        bool UnloadNugget(string nuggetId);
        IEnumerable<INuggetInfo> GetLoadedNuggets();
        object CreateInstance(string typeName, object[] args);
    }
}
