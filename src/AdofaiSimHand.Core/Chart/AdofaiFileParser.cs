using System;
using System.Collections.Generic;
using System.Globalization;
using AdofaiSimHand.Core.Json;

namespace AdofaiSimHand.Core.Chart
{
    /// <summary>
    /// Standalone offline .adofai chart parser (supports angleData & legacy pathData, SetSpeed, Twirl,
    /// Midspin 999, Pause, Hold, MultiPlanet, AutoPlayTiles, FreeRoam, and Multitap).
    /// </summary>
    public static class AdofaiFileParser
    {
        private static readonly Dictionary<char, double> PathDataAngles = new Dictionary<char, double>
        {
            { 'R', 0 }, { 'p', 15 }, { 'J', 30 }, { 'E', 45 }, { 'T', 60 }, { 'o', 75 },
            { 'U', 90 }, { 'q', 105 }, { 'G', 120 }, { 'Q', 135 }, { 'H', 150 }, { 'W', 165 },
            { 'L', 180 }, { 'x', 195 }, { 'N', 210 }, { 'Z', 225 }, { 'F', 240 }, { 'V', 255 },
            { 'D', 270 }, { 'Y', 285 }, { 'B', 300 }, { 'C', 315 }, { 'M', 330 }, { 'A', 345 },
            { '!', 999 }
        };

        public static ChartTimeline ParseJson(string jsonText, string chartName = "OfflineChart")
        {
            var root = LenientJson.Parse(jsonText) as Dictionary<string, object>;
            if (root == null)
                throw new FormatException("Invalid .adofai root JSON object.");

            double baseBpm = 120.0;
            double offsetSec = 0.0;
            string songName = chartName;

            if (root.TryGetValue("settings", out object settingsObj) && settingsObj is Dictionary<string, object> settings)
            {
                baseBpm = GetDouble(settings, "bpm", 120.0);
                offsetSec = GetDouble(settings, "offset", 0.0) / 1000.0;
                string s = GetString(settings, "song", null);
                if (!string.IsNullOrWhiteSpace(s)) songName = s;
            }

            var angles = ParseAngles(root);
            var actionsByFloor = ParseActionsByFloor(root);

            var tiles = new List<TileEvent>(angles.Count);
            double currentBpm = baseBpm > 0 ? baseBpm : 120.0;
            bool isCcw = false;
            int numPlanets = 2;
            bool autoEnabled = false;
            double currentTimeSec = 0.0;
            double currentBeat = 0.0;
            double prevExitAngle = 0.0;

            // Apply any floor-0 initialization events (Twirl / SetSpeed / MultiPlanet / AutoPlayTiles)
            if (actionsByFloor.TryGetValue(0, out var floor0Actions) && floor0Actions != null)
            {
                foreach (var act in floor0Actions)
                {
                    string et = GetString(act, "eventType", "");
                    switch (et)
                    {
                        case "Twirl": isCcw = !isCcw; break;
                        case "SetSpeed": currentBpm = ComputeNewBpm(act, currentBpm); break;
                        case "MultiPlanet":
                            string planets = GetString(act, "planets", "TwoPlanets");
                            numPlanets = planets.IndexOf("Three", StringComparison.OrdinalIgnoreCase) >= 0 ? 3 : 2;
                            break;
                        case "AutoPlayTiles":
                            string enabled = GetString(act, "enabled", "Enabled");
                            autoEnabled = !enabled.Equals("Disabled", StringComparison.OrdinalIgnoreCase);
                            break;
                    }
                }
            }

            for (int i = 0; i < angles.Count; i++)
            {
                int floor = i + 1;
                double rawAngle = angles[i];
                bool isMidspin = Math.Abs(rawAngle - 999.0) < 0.01;

                actionsByFloor.TryGetValue(floor, out var floorActions);

                double pauseBeats = 0.0;
                double holdBeats = 0.0;
                bool isHold = false;
                bool isFreeRoam = false;
                int tapsNeeded = 1;
                double speedAngleOffset = 0.0;
                bool hasDelayedSpeed = false;
                double delayedBpm = currentBpm;

                if (floorActions != null)
                {
                    foreach (var act in floorActions)
                    {
                        string et = GetString(act, "eventType", "");
                        switch (et)
                        {
                            case "Twirl":
                                isCcw = !isCcw;
                                break;
                            case "SetSpeed":
                                double ao = GetDouble(act, "angleOffset", 0.0);
                                double nextBpm = ComputeNewBpm(act, currentBpm);
                                if (Math.Abs(ao) > 1e-6)
                                {
                                    hasDelayedSpeed = true;
                                    speedAngleOffset = ao;
                                    delayedBpm = nextBpm;
                                }
                                else
                                {
                                    currentBpm = nextBpm;
                                }
                                break;
                            case "Pause":
                                pauseBeats += GetDouble(act, "duration", 0.0);
                                break;
                            case "Hold":
                                isHold = true;
                                holdBeats = GetDouble(act, "duration", 0.0);
                                break;
                            case "MultiPlanet":
                                string planets = GetString(act, "planets", "TwoPlanets");
                                numPlanets = planets.IndexOf("Three", StringComparison.OrdinalIgnoreCase) >= 0 ? 3 : 2;
                                break;
                            case "AutoPlayTiles":
                                string enabled = GetString(act, "enabled", "Enabled");
                                autoEnabled = !enabled.Equals("Disabled", StringComparison.OrdinalIgnoreCase);
                                break;
                            case "FreeRoam":
                                isFreeRoam = true;
                                break;
                            case "Multitap":
                            case "MultiTap":
                                tapsNeeded = Math.Max(1, (int)Math.Round(GetDouble(act, "taps", GetDouble(act, "count", 2.0))));
                                break;
                        }
                    }
                }

                if (isMidspin)
                {
                    tiles.Add(new TileEvent
                    {
                        TileIndex = floor,
                        HitTime1xSec = currentTimeSec,
                        TileBpm = currentBpm,
                        AngleDeg = 999.0,
                        BeatNumber = currentBeat,
                        IsMidspin = true,
                        IsAutoPlay = autoEnabled,
                        IsFreeRoam = isFreeRoam,
                        NumPlanets = numPlanets,
                        TapsNeeded = 1
                    });
                    prevExitAngle = NormalizeAngle(prevExitAngle + 180.0);
                    continue;
                }

                double travelDeg = ComputeTravelDegrees(prevExitAngle, rawAngle, isCcw, numPlanets);
                double travelBeats = travelDeg / 180.0;

                double secPerBeat = 60.0 / Math.Max(1e-3, currentBpm);
                double dt;
                if (hasDelayedSpeed && speedAngleOffset > 0 && speedAngleOffset < travelDeg)
                {
                    double part1Beats = speedAngleOffset / 180.0;
                    double part2Beats = (travelDeg - speedAngleOffset) / 180.0;
                    dt = part1Beats * secPerBeat + part2Beats * (60.0 / Math.Max(1e-3, delayedBpm));
                    currentBpm = delayedBpm;
                }
                else
                {
                    dt = travelBeats * secPerBeat;
                    if (hasDelayedSpeed) currentBpm = delayedBpm;
                }

                currentTimeSec += dt;
                currentBeat += travelBeats;

                double hitTime = currentTimeSec;
                double holdEndTime = hitTime;
                if (isHold && holdBeats > 0)
                {
                    holdEndTime = hitTime + holdBeats * (60.0 / Math.Max(1e-3, currentBpm));
                    currentTimeSec = holdEndTime;
                    currentBeat += holdBeats;
                }

                if (pauseBeats > 0)
                {
                    currentTimeSec += pauseBeats * (60.0 / Math.Max(1e-3, currentBpm));
                    currentBeat += pauseBeats;
                }

                tiles.Add(new TileEvent
                {
                    TileIndex = floor,
                    HitTime1xSec = hitTime,
                    TileBpm = currentBpm,
                    AngleDeg = travelDeg,
                    BeatNumber = currentBeat - pauseBeats - (isHold ? holdBeats : 0.0),
                    IsMidspin = false,
                    IsAutoPlay = autoEnabled,
                    IsFreeRoam = isFreeRoam,
                    IsHold = isHold,
                    HoldEndTime1xSec = holdEndTime,
                    NumPlanets = numPlanets,
                    TapsNeeded = tapsNeeded
                });

                prevExitAngle = NormalizeAngle(rawAngle);
            }

            // Resolve 0-duration Holds (duration == 0 in ADOFAI spans to the next tile without adding extra beats)
            for (int i = 0; i < tiles.Count; i++)
            {
                var t = tiles[i];
                if (!t.IsHold || t.HoldEndTime1xSec > t.HitTime1xSec + 1e-6) continue;

                double resolvedEnd = (i + 1 < tiles.Count && tiles[i + 1].HitTime1xSec > t.HitTime1xSec + 1e-6)
                    ? tiles[i + 1].HitTime1xSec
                    : t.HitTime1xSec + (60.0 / Math.Max(1e-3, t.TileBpm));

                tiles[i] = new TileEvent
                {
                    TileIndex = t.TileIndex,
                    HitTime1xSec = t.HitTime1xSec,
                    TileBpm = t.TileBpm,
                    AngleDeg = t.AngleDeg,
                    BeatNumber = t.BeatNumber,
                    IsMidspin = t.IsMidspin,
                    IsAutoPlay = t.IsAutoPlay,
                    IsFreeRoam = t.IsFreeRoam,
                    IsHold = true,
                    HoldEndTime1xSec = resolvedEnd,
                    NumPlanets = t.NumPlanets,
                    TapsNeeded = t.TapsNeeded
                };
            }

            return new ChartTimeline
            {
                ChartName = songName,
                BaseBpm = baseBpm,
                SongOffsetSec = offsetSec,
                Tiles = tiles,
                ChartFingerprint = ChartTimeline.ComputeFingerprint(tiles, baseBpm)
            };
        }

        private static List<double> ParseAngles(Dictionary<string, object> root)
        {
            var list = new List<double>();
            if (root.TryGetValue("angleData", out object adObj) && adObj is List<object> adList)
            {
                foreach (var o in adList)
                {
                    if (o is double d) list.Add(d);
                    else if (o != null && double.TryParse(o.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double p))
                        list.Add(p);
                }
                return list;
            }

            if (root.TryGetValue("pathData", out object pdObj) && pdObj is string pd)
            {
                foreach (char c in pd)
                {
                    if (PathDataAngles.TryGetValue(c, out double ang))
                        list.Add(ang);
                }
            }
            return list;
        }

        private static Dictionary<int, List<Dictionary<string, object>>> ParseActionsByFloor(Dictionary<string, object> root)
        {
            var map = new Dictionary<int, List<Dictionary<string, object>>>();
            if (!root.TryGetValue("actions", out object actObj) || !(actObj is List<object> actions))
                return map;

            foreach (var item in actions)
            {
                if (!(item is Dictionary<string, object> d)) continue;
                int floor = (int)Math.Round(GetDouble(d, "floor", -1));
                if (floor < 0) continue;
                if (!map.TryGetValue(floor, out var list))
                {
                    list = new List<Dictionary<string, object>>();
                    map[floor] = list;
                }
                list.Add(d);
            }
            return map;
        }

        private static double ComputeNewBpm(Dictionary<string, object> act, double currentBpm)
        {
            string speedType = GetString(act, "speedType", "Bpm");
            if (speedType.Equals("Multiplier", StringComparison.OrdinalIgnoreCase))
            {
                double mult = GetDouble(act, "bpmMultiplier", 1.0);
                return Math.Max(1e-3, currentBpm * mult);
            }
            double bpm = GetDouble(act, "beatsPerMinute", currentBpm);
            return Math.Max(1e-3, bpm);
        }

        private static double ComputeTravelDegrees(double prevAngle, double nextAngle, bool isCcw, int numPlanets)
        {
            double entry = NormalizeAngle(prevAngle + 180.0);
            double exit = NormalizeAngle(nextAngle);
            double diff = isCcw ? NormalizeAngle(exit - entry) : NormalizeAngle(entry - exit);
            if (numPlanets == 3)
            {
                // Three-planet orbits advance 120 deg per trailing planet spacing relative to standard 180 deg.
                diff = NormalizeAngle(diff - 60.0);
            }
            if (diff < 1e-6) diff = 360.0;
            return diff;
        }

        private static double NormalizeAngle(double a)
        {
            double r = a % 360.0;
            return r < 0 ? r + 360.0 : r;
        }

        private static double GetDouble(Dictionary<string, object> d, string key, double fallback)
        {
            if (d.TryGetValue(key, out object v))
            {
                if (v is double dv) return dv;
                if (v != null && double.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                    return parsed;
            }
            return fallback;
        }

        private static string GetString(Dictionary<string, object> d, string key, string fallback)
        {
            if (d.TryGetValue(key, out object v) && v != null)
                return v.ToString();
            return fallback;
        }
    }
}
