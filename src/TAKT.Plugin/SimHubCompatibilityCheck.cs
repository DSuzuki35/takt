using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

using SimHub.Plugins;

namespace TAKT.Plugin;

/// <summary>
/// Describes whether the loaded SimHub build exposes the exact ShakeIt surface
/// expected by the separately loaded adapter.
/// </summary>
public sealed class SimHubCompatibilityResult
{
    internal SimHubCompatibilityResult(bool isCompatible, string statusMessage)
    {
        IsCompatible = isCompatible;
        StatusMessage = statusMessage;
    }

    /// <summary>
    /// Gets a value indicating whether the allowlist and all signature probes passed.
    /// </summary>
    public bool IsCompatible { get; }

    /// <summary>
    /// Gets the operator-facing health-check result.
    /// </summary>
    public string StatusMessage { get; }
}

/// <summary>
/// Performs the version and reflection checks that protect the documented entry
/// assembly from loading incompatible ShakeIt types.
/// </summary>
public static class SimHubCompatibilityCheck
{
    private const string SimHubAssemblyFileName = "SimHub.Plugins.dll";
    private const string OutputManagerTypeName = "SimHub.Plugins.DataPlugins.ShakeItV3.Settings.IOutputManager";
    private const string AudioRendererTypeName = "SimHub.Plugins.DataPlugins.ShakeItV3.Outputs.Audio.Renderers.IAudioRenderer";
    private const string ToneRendererTypeName = "SimHub.Plugins.DataPlugins.ShakeItV3.Outputs.Audio.Renderers.IToneRenderer";
    private const string MotorsWithFrequencyOutputManagerBaseTypeName = "SimHub.Plugins.DataPlugins.ShakeItV3.Device.MotorsWithFrequencyOutputManagerBase";
    private const string ShakeItChannelsInfoProviderTypeName = "SimHub.Plugins.DataPlugins.ShakeItV3.Device.IShakeItChannelsInfoProvider";
    private const string ChannelInformationTypeName = "SimHub.Plugins.DataPlugins.ShakeItV3.Device.MotorsWithFrequency.ChannelInformation";
    private const string DeviceChannelActivationSettingsTypeName = "SimHub.Plugins.DataPlugins.ShakeItV3.Device.MotorsWithFrequency.DeviceChannelActivationSettings";
    private const string ShakeItBaseTypeName = "SimHub.Plugins.DataPlugins.ShakeItV3.ShakeITV3PluginBase`2";
    private const string OutputManagerConverterTypeName = "SimHub.Plugins.DataPlugins.ShakeItV3.Utilities.OutputManagerJsonConverter";

    /// <summary>
    /// Checks the installed SimHub assembly and its required ShakeIt member surface.
    /// </summary>
    /// <param name="simHubDirectory">The directory containing the SimHub installation.</param>
    /// <returns>A result suitable for the settings UI and plugin log.</returns>
    public static SimHubCompatibilityResult Check(string simHubDirectory)
    {
        if (string.IsNullOrWhiteSpace(simHubDirectory))
        {
            return Failure("SimHub compatibility check failed: the SimHub directory is empty.");
        }

        string assemblyPath = Path.Combine(simHubDirectory, SimHubAssemblyFileName);
        if (!File.Exists(assemblyPath))
        {
            return Failure("SimHub compatibility check failed: SimHub.Plugins.dll was not found at '" + assemblyPath + "'.");
        }

        try
        {
            // Compatibility is decided by the ShakeIt API surface (the signature probes below),
            // NOT by an exact SimHub build number. TAKT loads on any SimHub whose ShakeIt member
            // surface still matches what the adapter needs; if the surface has drifted, the probes
            // below fail with a specific reason and the plugin degrades to its documented fallback.
            Assembly loadedAssembly = typeof(PluginManager).Assembly;
            Version? loadedVersion = loadedAssembly.GetName().Version;

            Type? outputManager = loadedAssembly.GetType(OutputManagerTypeName, false);
            if (!HasEffectUpdateSignature(outputManager))
            {
                return Failure("Unsupported SimHub build: IOutputManager.EffectUpdate signature is unavailable.");
            }

            Type? audioRenderer = loadedAssembly.GetType(AudioRendererTypeName, false);
            if (!HasMethodSignature(audioRenderer, "GetCurrentGain", typeof(float)))
            {
                return Failure("Unsupported SimHub build: IAudioRenderer.GetCurrentGain signature is unavailable.");
            }

            Type? toneRenderer = loadedAssembly.GetType(ToneRendererTypeName, false);
            if (toneRenderer == null ||
                audioRenderer == null ||
                !audioRenderer.IsAssignableFrom(toneRenderer) ||
                !HasMethodSignature(toneRenderer, "GetCurrentFrequency", typeof(float)))
            {
                return Failure("Unsupported SimHub build: IToneRenderer frequency signature is unavailable.");
            }

            Type? effectOutput = loadedAssembly.GetType("SimHub.Plugins.DataPlugins.ShakeItV3.Outputs.EffectOutput", false);
            Type? outputManagerBase = loadedAssembly.GetType(MotorsWithFrequencyOutputManagerBaseTypeName, false);
            if (!HasUpdateOutputSignature(outputManagerBase, audioRenderer, effectOutput))
            {
                return Failure("Unsupported SimHub build: MotorsWithFrequencyOutputManagerBase.UpdateOutput signature is unavailable.");
            }

            Type? channelsInfoProvider = loadedAssembly.GetType(ShakeItChannelsInfoProviderTypeName, false);
            Type? channelInformation = loadedAssembly.GetType(ChannelInformationTypeName, false);
            if (!HasGetChannelsSignature(channelsInfoProvider, outputManagerBase, channelInformation))
            {
                return Failure("Unsupported SimHub build: IShakeItChannelsInfoProvider.GetChannels signature is unavailable.");
            }

            Type? channelActivationSettings = loadedAssembly.GetType(DeviceChannelActivationSettingsTypeName, false);
            if (channelActivationSettings == null || !channelActivationSettings.IsClass)
            {
                return Failure("Unsupported SimHub build: DeviceChannelActivationSettings is unavailable.");
            }

            Type? shakeItBase = loadedAssembly.GetType(ShakeItBaseTypeName, false);
            if (shakeItBase == null || !shakeItBase.IsClass || !shakeItBase.IsAbstract || !shakeItBase.IsGenericTypeDefinition)
            {
                return Failure("Unsupported SimHub build: ShakeITV3PluginBase signature is unavailable.");
            }

            Type? converter = loadedAssembly.GetType(OutputManagerConverterTypeName, false);
            PropertyInfo? actionTypes = converter?.GetProperty("ActionTypes", BindingFlags.Public | BindingFlags.Static);
            if (actionTypes == null || actionTypes.GetMethod == null || !actionTypes.GetMethod.IsStatic)
            {
                return Failure("Unsupported SimHub build: OutputManagerJsonConverter.ActionTypes is unavailable.");
            }

            return new SimHubCompatibilityResult(true, "SimHub build " + FormatVersion(loadedVersion) + "; required ShakeIt signatures verified.");
        }
        catch (Exception ex)
        {
            return Failure("SimHub compatibility check failed: " + ex.Message);
        }
    }

    private static bool HasEffectUpdateSignature(Type? outputManager)
    {
        if (outputManager == null)
        {
            return false;
        }

        MethodInfo? method = outputManager.GetMethod("EffectUpdate", BindingFlags.Public | BindingFlags.Instance);
        if (method == null || method.ReturnType != typeof(int))
        {
            return false;
        }

        ParameterInfo[] parameters = method.GetParameters();
        if (parameters.Length != 3 ||
            parameters[0].ParameterType != typeof(bool) ||
            parameters[1].ParameterType != typeof(double))
        {
            return false;
        }

        Type effectOutputs = parameters[2].ParameterType;
        return effectOutputs.IsGenericType &&
               effectOutputs.GetGenericTypeDefinition() == typeof(IList<>) &&
               effectOutputs.GetGenericArguments()[0].FullName == "SimHub.Plugins.DataPlugins.ShakeItV3.Outputs.EffectOutput";
    }

    private static bool HasMethodSignature(Type? type, string methodName, Type returnType)
    {
        if (type == null)
        {
            return false;
        }

        MethodInfo? method = type.GetMethod(methodName, BindingFlags.Public | BindingFlags.Instance);
        return method != null && method.ReturnType == returnType && method.GetParameters().Length == 0;
    }

    private static bool HasUpdateOutputSignature(Type? outputManagerBase, Type? audioRenderer, Type? effectOutput)
    {
        if (outputManagerBase == null || audioRenderer == null || effectOutput == null)
        {
            return false;
        }

        MethodInfo? method = outputManagerBase.GetMethod("UpdateOutput", BindingFlags.NonPublic | BindingFlags.Instance);
        if (method == null || method.ReturnType != typeof(void))
        {
            return false;
        }

        ParameterInfo[] parameters = method.GetParameters();
        if (parameters.Length != 4)
        {
            return false;
        }

        Type effectOutputs = typeof(IList<>).MakeGenericType(effectOutput);
        Type renderers = typeof(List<>).MakeGenericType(audioRenderer);
        return parameters[0].ParameterType == typeof(bool) &&
               parameters[1].ParameterType == typeof(double) &&
               parameters[2].ParameterType == effectOutputs &&
               parameters[3].ParameterType == renderers;
    }

    private static bool HasGetChannelsSignature(Type? provider, Type? outputManagerBase, Type? channelInformation)
    {
        if (provider == null || outputManagerBase == null || channelInformation == null)
        {
            return false;
        }

        MethodInfo? method = provider.GetMethod("GetChannels", BindingFlags.Public | BindingFlags.Instance);
        if (method == null || method.ReturnType != typeof(List<>).MakeGenericType(channelInformation))
        {
            return false;
        }

        ParameterInfo[] parameters = method.GetParameters();
        return parameters.Length == 1 && parameters[0].ParameterType == outputManagerBase;
    }

    private static string FormatVersion(Version? version)
    {
        return version == null ? "unknown" : version.ToString();
    }

    private static SimHubCompatibilityResult Failure(string message)
    {
        return new SimHubCompatibilityResult(false, message);
    }
}
