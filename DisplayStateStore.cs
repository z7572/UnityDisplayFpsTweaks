using System;
using System.Globalization;
using System.IO;
using BepInEx.Logging;

namespace UnityDisplayFpsTweaks;

internal enum ActiveDisplayState
{
    Windowed,
    BorderlessFullscreen,
    BorderlessMaximized
}

/// <summary>
/// Persists the last active display mode and normal windowed dimensions beside the BepInEx config file
/// without triggering ConfigHotReloader on the main .cfg file.
/// </summary>
internal sealed class DisplayStateStore
{
    private const string KeyState = "State";
    private const string KeyWindowedWidth = "WindowedWidth";
    private const string KeyWindowedHeight = "WindowedHeight";

    private readonly string _stateFilePath;
    private readonly ManualLogSource _log;

    private bool _hasSaved;
    private ActiveDisplayState _lastSavedState;
    private int _lastSavedWindowedWidth;
    private int _lastSavedWindowedHeight;

    public DisplayStateStore(string configFilePath, ManualLogSource log)
    {
        _log = log;
        _stateFilePath = ResolveStateFilePath(configFilePath);
    }

    public bool TryLoad(out ActiveDisplayState state, out int windowedWidth, out int windowedHeight)
    {
        state = ActiveDisplayState.Windowed;
        windowedWidth = 0;
        windowedHeight = 0;

        if (string.IsNullOrEmpty(_stateFilePath) || !File.Exists(_stateFilePath))
        {
            return false;
        }

        try
        {
            bool hasState = false;
            string[] lines = File.ReadAllLines(_stateFilePath);
            foreach (string rawLine in lines)
            {
                if (string.IsNullOrEmpty(rawLine))
                {
                    continue;
                }

                string line = rawLine.Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == ';')
                {
                    continue;
                }

                int eqIndex = line.IndexOf('=');
                if (eqIndex <= 0)
                {
                    continue;
                }

                string key = line.Substring(0, eqIndex).Trim();
                string value = line.Substring(eqIndex + 1).Trim();

                if (string.Equals(key, KeyState, StringComparison.OrdinalIgnoreCase))
                {
                    if (TryParseState(value, out ActiveDisplayState parsedState))
                    {
                        state = parsedState;
                        hasState = true;
                    }
                }
                else if (string.Equals(key, KeyWindowedWidth, StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int w) && w > 0)
                    {
                        windowedWidth = w;
                    }
                }
                else if (string.Equals(key, KeyWindowedHeight, StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int h) && h > 0)
                    {
                        windowedHeight = h;
                    }
                }
            }

            if (hasState)
            {
                _hasSaved = true;
                _lastSavedState = state;
                _lastSavedWindowedWidth = windowedWidth;
                _lastSavedWindowedHeight = windowedHeight;
            }

            return hasState;
        }
        catch (Exception ex)
        {
            _log.LogWarning($"Failed to read saved display state: {ex.Message}");
            return false;
        }
    }

    public void SaveIfChanged(ActiveDisplayState state, int windowedWidth, int windowedHeight)
    {
        if (string.IsNullOrEmpty(_stateFilePath))
        {
            return;
        }

        int normalizedW = windowedWidth > 0 ? windowedWidth : 0;
        int normalizedH = windowedHeight > 0 ? windowedHeight : 0;

        if (_hasSaved &&
            _lastSavedState == state &&
            _lastSavedWindowedWidth == normalizedW &&
            _lastSavedWindowedHeight == normalizedH)
        {
            return;
        }

        try
        {
            string directory = Path.GetDirectoryName(_stateFilePath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string content =
                $"{KeyState}={FormatState(state)}{Environment.NewLine}" +
                $"{KeyWindowedWidth}={normalizedW.ToString(CultureInfo.InvariantCulture)}{Environment.NewLine}" +
                $"{KeyWindowedHeight}={normalizedH.ToString(CultureInfo.InvariantCulture)}{Environment.NewLine}";

            File.WriteAllText(_stateFilePath, content);

            _hasSaved = true;
            _lastSavedState = state;
            _lastSavedWindowedWidth = normalizedW;
            _lastSavedWindowedHeight = normalizedH;
        }
        catch (Exception ex)
        {
            _log.LogWarning($"Failed to save display state: {ex.Message}");
        }
    }

    private static string ResolveStateFilePath(string configFilePath)
    {
        if (string.IsNullOrEmpty(configFilePath))
        {
            return null;
        }

        string directory = Path.GetDirectoryName(configFilePath);
        string baseName = Path.GetFileNameWithoutExtension(configFilePath);
        if (string.IsNullOrEmpty(baseName))
        {
            baseName = PluginInfo.Guid;
        }

        return string.IsNullOrEmpty(directory)
            ? baseName + ".state"
            : Path.Combine(directory, baseName + ".state");
    }

    private static string FormatState(ActiveDisplayState state)
    {
        return state switch
        {
            ActiveDisplayState.Windowed => "Windowed",
            ActiveDisplayState.BorderlessFullscreen => "BorderlessFullscreen",
            ActiveDisplayState.BorderlessMaximized => "BorderlessMaximized",
            _ => "Windowed"
        };
    }

    private static bool TryParseState(string value, out ActiveDisplayState state)
    {
        if (string.Equals(value, "Windowed", StringComparison.OrdinalIgnoreCase))
        {
            state = ActiveDisplayState.Windowed;
            return true;
        }

        if (string.Equals(value, "BorderlessFullscreen", StringComparison.OrdinalIgnoreCase))
        {
            state = ActiveDisplayState.BorderlessFullscreen;
            return true;
        }

        if (string.Equals(value, "BorderlessMaximized", StringComparison.OrdinalIgnoreCase))
        {
            state = ActiveDisplayState.BorderlessMaximized;
            return true;
        }

        state = ActiveDisplayState.Windowed;
        return false;
    }
}
