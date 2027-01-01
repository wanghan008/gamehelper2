// <copyright file="PerformanceStats.cs" company="None">
// Copyright (c) None. All rights reserved.
// </copyright>

namespace GameHelper.Ui
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Numerics;
    using Coroutine;
    using CoroutineEvents;
    using ImGuiNET;
    using Utils;

    /// <summary>
    ///     Visualize the co-routines stats.
    /// </summary>
    public static class PerformanceStats
    {
        private static readonly Dictionary<string, MovingAverage> MovingAverageValue = new();

        private static bool isPerformanceWindowHovered;
        private static long lastMemorySampleTimestamp;
        private static long cachedPrivateMemoryBytes;
        private static TimeSpan previousCpuTime;
        private static long previousAllocatedBytes;
        private static double cachedCpuPercent;
        private static double cachedManagedAllocationBytesPerSecond;
        private static int cachedGen0Collections;
        private static int cachedGen1Collections;
        private static int cachedGen2Collections;

        /// <summary>
        ///     Initializes the co-routines.
        /// </summary>
        internal static void InitializeCoroutines()
        {
            CoroutineHandler.Start(PerformanceStatRenderCoRoutine(), priority: UiRenderPriority.CoreWindows);
        }

        /// <summary>
        ///     Draws the window to display the perf stats.
        /// </summary>
        /// <returns>co-routine IWait.</returns>
        private static IEnumerator<Wait> PerformanceStatRenderCoRoutine()
        {
            var pos = new Vector2(0, 100);
            while (true)
            {
                yield return new Wait(GameHelperEvents.OnRender);
                if (Core.GHSettings.ShowPerfStats)
                {
                    if (Core.GHSettings.HidePerfStatsWhenBg && !Core.Process.Foreground)
                    {
                        continue;
                    }

                    ImGui.SetNextWindowPos(pos);
                    if (isPerformanceWindowHovered)
                    {
                        ImGui.PushStyleColor(ImGuiCol.WindowBg, Vector4.Zero);
                        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
                    }

                    ImGui.Begin("Perf Stats Window", ImGuiHelper.TransparentWindowFlags);

                    if (isPerformanceWindowHovered)
                    {
                        ImGui.PopStyleVar();
                        ImGui.PopStyleColor();
                    }

                    isPerformanceWindowHovered = ImGui.IsMouseHoveringRect(Vector2.Zero, ImGui.GetWindowSize());
                    if (isPerformanceWindowHovered)
                    {
                        ImGui.PushStyleColor(ImGuiCol.Text, Vector4.Zero);
                    }

                    if (!Core.GHSettings.MinimumPerfStats)
                    {
                        ImGui.Text("Performance Related Stats");
                        // Sample process/GC diagnostics once per second; do not open a process
                        // handle or query GC counters on every overlay frame.
                        var sampleTimestamp = Stopwatch.GetTimestamp();
                        if (sampleTimestamp - lastMemorySampleTimestamp >= Stopwatch.Frequency)
                        {
                            using var proc = Process.GetCurrentProcess();
                            var cpuTime = proc.TotalProcessorTime;
                            var allocatedBytes = GC.GetTotalAllocatedBytes(false);
                            if (lastMemorySampleTimestamp != 0)
                            {
                                var elapsedSeconds = (sampleTimestamp - lastMemorySampleTimestamp) / (double)Stopwatch.Frequency;
                                cachedCpuPercent = Math.Max(
                                    0d,
                                    (cpuTime - previousCpuTime).TotalSeconds / elapsedSeconds /
                                    Math.Max(1, Environment.ProcessorCount) * 100d);
                                cachedManagedAllocationBytesPerSecond = Math.Max(
                                    0d,
                                    (allocatedBytes - previousAllocatedBytes) / elapsedSeconds);
                            }

                            cachedPrivateMemoryBytes = proc.PrivateMemorySize64;
                            previousCpuTime = cpuTime;
                            previousAllocatedBytes = allocatedBytes;
                            cachedGen0Collections = GC.CollectionCount(0);
                            cachedGen1Collections = GC.CollectionCount(1);
                            cachedGen2Collections = GC.CollectionCount(2);
                            lastMemorySampleTimestamp = sampleTimestamp;
                        }

                        ImGui.Text($"Process CPU: {cachedCpuPercent:F1}%");
                        ImGui.Text($"Private Memory: {cachedPrivateMemoryBytes / (1024 * 1024)} MB");
                        ImGui.Text($"Managed Allocation: {cachedManagedAllocationBytesPerSecond / (1024d * 1024d):F2} MB/s");
                        ImGui.Text($"GC Collections (0/1/2): {cachedGen0Collections}/{cachedGen1Collections}/{cachedGen2Collections}");

                        ImGui.Text($"Total Event Coroutines: {CoroutineHandler.EventCount}");
                        ImGui.Text($"Total Tick Coroutines: {CoroutineHandler.TickingCount}");
                    }

                    var cAI = Core.States.InGameStateObject.CurrentAreaInstance;
                    ImGui.Text($"Total Entities: {cAI.AwakeEntities.Count}");
                    if (Core.GHSettings.DisableAllCounters == false)
                    {
                        ImGui.Text($"Awake Entities: {cAI.NetworkBubbleEntityCount}");
                        ImGui.Text($"Useless Awake:  {cAI.UselessAwakeEntities}");
                    }

                    var fps = ImGui.GetIO().Framerate;
                    ImGui.Text($"FPS: {fps}");

                    if (!Core.GHSettings.MinimumPerfStats)
                    {
                        ImGui.NewLine();
                        ImGui.Text($"==Average of last {(int)(1440 / fps)} seconds==");
                        for (var i = 0; i < Core.CoroutinesRegistrar.Count; i++)
                        {
                            var coroutine = Core.CoroutinesRegistrar[i];
                            if (coroutine.IsFinished)
                            {
                                Core.CoroutinesRegistrar.Remove(coroutine);
                            }

                            if (MovingAverageValue.TryGetValue(coroutine.Name, out var value))
                            {
                                value.ComputeAverage(
                                    coroutine.LastMoveNextTime.TotalMilliseconds,
                                    coroutine.MoveNextCount);
                                ImGui.Text($"{coroutine.Name}: {value.Average:0.00}(ms)");
                            }
                            else
                            {
                                MovingAverageValue[coroutine.Name] = new MovingAverage();
                            }
                        }
                    }

                    if (isPerformanceWindowHovered)
                    {
                        ImGui.PopStyleColor();
                    }

                    ImGui.End();
                }
            }
        }

        private class MovingAverage
        {
            private readonly Queue<double> samples = new();
            private readonly int windowSize = 144 * 10; // 10 seconds moving average @ 144 FPS.
            private int lastIterationNumber;
            private double sampleAccumulator;

            public double Average { get; private set; }

            /// <summary>
            ///     Computes a new windowed average each time a new sample arrives.
            /// </summary>
            /// <param name="newSample">new sample to add into the moving average.</param>
            /// <param name="iterationNumber">iteration number who's sample you are adding.</param>
            public void ComputeAverage(double newSample, int iterationNumber)
            {
                if (iterationNumber <= this.lastIterationNumber)
                {
                    return;
                }

                this.lastIterationNumber = iterationNumber;
                this.sampleAccumulator += newSample;
                this.samples.Enqueue(newSample);

                if (this.samples.Count > this.windowSize)
                {
                    this.sampleAccumulator -= this.samples.Dequeue();
                }

                this.Average = this.sampleAccumulator / this.samples.Count;
            }
        }
    }
}
