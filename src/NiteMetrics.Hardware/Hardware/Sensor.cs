// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
// Copyright (C) gOOvER, LibreHardwareMonitor and Contributors.
// All Rights Reserved.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;

namespace LibreHardwareMonitor.Hardware;

internal class Sensor : ISensor
{
    private const int MaxDecompressedSettingsBytes = 1024 * 1024; // 1 MiB safety cap

    private readonly string _defaultName;
    private readonly Hardware _hardware;
    private readonly ISettings _settings;
    private readonly bool _trackMinMax;
    private readonly object _valuesLock = new();
    private readonly Queue<SensorValue> _values = new();
    private int _count;
    private float? _currentValue;
    private string _name;
    private float _sum;
    private SensorValue? _lastValue;
    private SensorValue? _secondLastValue;

    // Default to TimeSpan.Zero to prevent 24h RAM bloat in background telemetry scenarios.
    private TimeSpan _valuesTimeWindow = TimeSpan.Zero;

    public Sensor(string name, int index, SensorType sensorType, Hardware hardware, ISettings settings) :
        this(name, index, sensorType, hardware, null, settings)
    { }

    public Sensor(string name, int index, SensorType sensorType, Hardware hardware, ParameterDescription[] parameterDescriptions, ISettings settings) :
        this(name, index, false, sensorType, hardware, parameterDescriptions, settings)
    { }

    public Sensor(
        string name,
        int index,
        bool defaultHidden,
        SensorType sensorType,
        Hardware hardware,
        ParameterDescription[] parameterDescriptions,
        ISettings settings,
        bool disableHistory = false)
    {
        Index = index;
        IsDefaultHidden = defaultHidden;
        SensorType = sensorType;
        _hardware = hardware;

        Parameter[] parameters = new Parameter[parameterDescriptions?.Length ?? 0];
        for (int i = 0; i < parameters.Length; i++)
        {
            if (parameterDescriptions != null)
                parameters[i] = new Parameter(parameterDescriptions[i], this, settings);
        }

        Parameters = parameters;

        _settings = settings;
        _defaultName = name;
        _name = settings.GetValue(new Identifier(Identifier, "name").ToString(), name);
        _trackMinMax = !disableHistory;
        if (disableHistory)
        {
            _valuesTimeWindow = TimeSpan.Zero;
        }

        GetSensorValuesFromSettings();

        hardware.Closing += delegate { SetSensorValuesToSettings(); };
    }

    public IControl Control { get; internal set; }

    public IHardware Hardware => _hardware;

    public Identifier Identifier => field ??= new Identifier(_hardware.Identifier, SensorType.ToString().ToLowerInvariant(), Index.ToString(CultureInfo.InvariantCulture));

    public int Index { get; }

    public bool IsDefaultHidden { get; }

    public float? Max { get; private set; }

    public float? Min { get; private set; }

    public string Name
    {
        get => _name;
        set
        {
            string identifier = new Identifier(Identifier, "name").ToString();

            if (!string.IsNullOrEmpty(value))
            {
                _name = value;
                _settings.SetValue(identifier, value);
            }
            else
            {
                _name = _defaultName;
                _settings.Remove(identifier);
            }
        }
    }

    public IReadOnlyList<IParameter> Parameters { get; }

    public SensorType SensorType { get; }

    public virtual float? Value
    {
        get => _currentValue;
        set
        {
            if (_valuesTimeWindow != TimeSpan.Zero)
            {
                DateTime now = DateTime.UtcNow;
                lock (_valuesLock)
                {
                    while (_values.Count > 0 && now - _values.Peek().Time > _valuesTimeWindow)
                        _values.Dequeue();

                    if (value.HasValue)
                    {
                        _sum += value.Value;
                        _count++;
                        if (_count == 4)
                        {
                            AppendValueLocked(_sum / _count, now);
                            _sum = 0;
                            _count = 0;
                        }
                    }
                }
            }

            _currentValue = value;
            if (_trackMinMax && value.HasValue && !float.IsNaN(value.Value) && !float.IsInfinity(value.Value))
            {
                if (!Min.HasValue || Min > value)
                    Min = value;

                if (!Max.HasValue || Max < value)
                    Max = value;
            }
        }
    }

    public IEnumerable<SensorValue> Values
    {
        get
        {
            lock (_valuesLock)
            {
                return _values.ToArray();
            }
        }
    }

    public TimeSpan ValuesTimeWindow
    {
        get => _valuesTimeWindow;
        set
        {
            _valuesTimeWindow = value;
            if (value == TimeSpan.Zero)
                ClearValues();
        }
    }

    public void ResetMin() => Min = null;

    public void ResetMax() => Max = null;

    public void ClearValues()
    {
        lock (_valuesLock)
        {
            _values.Clear();
            _lastValue = null;
            _secondLastValue = null;
        }
    }

    public void Accept(IVisitor visitor)
    {
        if (visitor == null)
            throw new ArgumentNullException(nameof(visitor));

        visitor.VisitSensor(this);
    }

    public void Traverse(IVisitor visitor)
    {
        foreach (IParameter parameter in Parameters)
            parameter.Accept(visitor);
    }

    private void SetSensorValuesToSettings()
    {
        SensorValue[] snapshot;
        lock (_valuesLock)
        {
            if (_values.Count == 0)
                return;

            snapshot = _values.ToArray();
        }

        using MemoryStream memoryStream = new();
        using GZipStream gZipStream = new(memoryStream, CompressionMode.Compress);
        using BufferedStream outputStream = new(gZipStream, 65536);
        using (BinaryWriter binaryWriter = new(outputStream))
        {
            long t = 0;

            foreach (SensorValue sensorValue in snapshot)
            {
                long v = sensorValue.Time.ToBinary();
                binaryWriter.Write(v - t);
                t = v;
                binaryWriter.Write(sensorValue.Value);
            }

            binaryWriter.Flush();
        }

        _settings.SetValue(new Identifier(Identifier, "values").ToString(), Convert.ToBase64String(memoryStream.ToArray()));
    }

    private void GetSensorValuesFromSettings()
    {
        string name = new Identifier(Identifier, "values").ToString();
        string s = _settings.GetValue(name, null);

        if (!string.IsNullOrEmpty(s))
        {
            try
            {
                byte[] array = Convert.FromBase64String(s);
                DateTime now = DateTime.UtcNow;

                using MemoryStream memoryStream = new(array);
                using GZipStream gZipStream = new(memoryStream, CompressionMode.Decompress);
                using MemoryStream destination = new();

                byte[] copyBuf = new byte[4096];
                int totalRead = 0;
                int bytesRead;
                while ((bytesRead = gZipStream.Read(copyBuf, 0, copyBuf.Length)) > 0)
                {
                    totalRead += bytesRead;
                    if (totalRead > MaxDecompressedSettingsBytes)
                        return;

                    destination.Write(copyBuf, 0, bytesRead);
                }

                destination.Seek(0, SeekOrigin.Begin);

                using BinaryReader reader = new(destination);
                lock (_valuesLock)
                {
                    try
                    {
                        long t = 0;
                        long readLen = reader.BaseStream.Length - reader.BaseStream.Position;
                        while (readLen > 0)
                        {
                            t += reader.ReadInt64();
                            DateTime time = DateTime.FromBinary(t);
                            if (time > now)
                                break;

                            float value = reader.ReadSingle();
                            AppendValueLocked(value, time);
                            readLen = reader.BaseStream.Length - reader.BaseStream.Position;
                        }
                    }
                    catch (EndOfStreamException)
                    { }
                }
            }
            catch
            {
                // Ignored.
            }
        }

        lock (_valuesLock)
        {
            if (_values.Count > 0)
                AppendValueLocked(float.NaN, DateTime.UtcNow);
        }

        _settings.Remove(name);
    }

    private void AppendValueLocked(float value, DateTime time)
    {
        if (_lastValue.HasValue && _secondLastValue.HasValue &&
            _lastValue.Value.Value == value && _secondLastValue.Value.Value == value)
        {
            _lastValue = new SensorValue(value, time);
            return;
        }

        var next = new SensorValue(value, time);
        _values.Enqueue(next);
        _secondLastValue = _lastValue;
        _lastValue = next;
    }
}
