using System;
using System.Linq;
using System.Runtime.CompilerServices;

namespace AutoCAD.Gateway.Services;

/// <summary>
/// Resuelve el servicio de Civil 3D adecuado según el host. Aísla la carga de AeccDbMgd:
/// solo se instancia <see cref="Civil3DService"/> si el ensamblado ya está cargado en el proceso.
/// </summary>
public static class Civil3DServiceFactory
{
    private const string CivilAssemblyName = "AeccDbMgd";
    private static readonly ICivil3DService Nulo = new NullCivil3DService();
    private static readonly object SyncRoot = new();
    private static volatile ICivil3DService? _civil;
    private static volatile bool _probed;
    private static bool _assemblyLoadRegistered;

    /// <summary>Obtiene el servicio de Civil 3D (real si Civil 3D está activo, nulo en caso contrario).</summary>
    public static ICivil3DService Resolve()
    {
        ICivil3DService? cached = _civil;
        if (cached is not null)
        {
            return cached;
        }

        if (_probed)
        {
            return Nulo;
        }

        lock (SyncRoot)
        {
            if (_civil is not null)
            {
                return _civil;
            }

            if (_probed)
            {
                return Nulo;
            }

            if (!_assemblyLoadRegistered)
            {
                AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
                _assemblyLoadRegistered = true;
            }

            bool civilCargado = AppDomain.CurrentDomain.GetAssemblies()
                .Any(a => string.Equals(a.GetName().Name, CivilAssemblyName, StringComparison.OrdinalIgnoreCase));
            if (!civilCargado)
            {
                _probed = true;
                return Nulo;
            }

            _civil = CrearServicioReal();
            _probed = true;
            return _civil;
        }
    }

    private static void OnAssemblyLoad(object? sender, AssemblyLoadEventArgs args)
    {
        if (_civil is not null)
        {
            return;
        }

        if (string.Equals(args.LoadedAssembly.GetName().Name, CivilAssemblyName, StringComparison.OrdinalIgnoreCase))
        {
            lock (SyncRoot)
            {
                _probed = false;
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ICivil3DService CrearServicioReal() => new Civil3DService();
}
