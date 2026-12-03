using System;
using System.Collections.Generic;
using UnityEngine;

namespace KingdomBot
{
    /// <summary>
    /// Strategy layer (v1). Called whenever the CommandQueue is idle; pushes a short plan (1-3 commands)
    /// so that the situation is re-evaluated every few seconds.
    /// </summary>
    public class Brain
    {
        readonly Plugin _pl;
        public string Status = "idle";
        readonly Dictionary<int, float> _cooldown = new Dictionary<int, float>();   // payable/beggar id -> time until which we ignore it
        int _lastCastleUpgradeDay = -1;
        float _lastTap = -100f;
        int _coinsAtTap = -1, _tapFails; float _noRecruitUntil;
        float _gameOverAt = -1f;
        bool _failCounted;
        public bool AutoRestart = true;
        bool _safeMode;
        bool _armyFirst;
        LegacyBrain _legacy;          // current plan is a retreat/home plan -> do not interrupt it
        public int Runs = 0;
        string _lastLogged = "";

        // Tunables
        public float AcreTarget = 120f;      // BY_THE_SEVENTH_DAY: forest gap width by day counter 6
        public int GallopFromDay = 8;        // ON_THE_NINTH_DAY: first gallop must happen at day counter >= 8
        /// <summary>"main": no walls on day 0, castle upgrade on day 1 -> free walls (ON_THE_SECOND_DAY).
        /// "fire3": first campfire only on day counter 2 (ON_THE_THIRD_DAY), survive two nights by evading.</summary>
        public string Mode = "master";        // effective mode of the current run
        public string ConfigMode = "auto";   // auto | main | early | challenge (old names are aliases)
        public string RunType = "main";      // run type of the current run; Mode = phase derived from it every step
        public bool PacifistEnabled = true;
        float _newGameAt = -1f;
        public bool AcreRun = false;       // dedicated run: heavy forest clearing until day 6

        public Brain(Plugin pl) { _pl = pl; }

        void Push(string c) { _pl.Queue.Enqueue(c); }
        bool OnCooldown(int id) { float t; return _cooldown.TryGetValue(id, out t) && Time.time < t; }
        void Cool(int id, float s) { _cooldown[id] = Time.time + s; }

        public bool MaySprint
        {
            get
            {
                if (Mode == "pacifist" || Mode == "fire3" || Mode == "army1") return true;
                if (Campaign.Has(Campaign.NinthDay) == true) return true;   // already unlocked: no need to wait
                return GameState.Day >= GallopFromDay;
            }
        }

        static string ModeFile { get { return System.IO.Path.Combine(Plugin.Dir, "run_mode.txt"); } }

        /// <summary>Old mode names map to the three run types.</summary>
        public static string NormalizeRunType(string m)
        {
            switch ((m ?? "").Trim().ToLowerInvariant())
            {
                case "auto": return "auto";
                case "early": case "army1": case "feast": case "acre": return "early";
                case "challenge": case "fire3": case "pacifist": return "challenge";
                default: return "main";   // main, master, survive
            }
        }

        void ChooseModeForRun(bool continuing)
        {
            string cfg = NormalizeRunType(ConfigMode);
            string saved = null;
            try { if (continuing && System.IO.File.Exists(ModeFile)) saved = NormalizeRunType(System.IO.File.ReadAllText(ModeFile)); } catch { }
            if (cfg == "auto" && !string.IsNullOrEmpty(saved) && saved != "auto") RunType = saved;           // a loaded run keeps its type
            else RunType = cfg == "auto" ? Campaign.PickMode(PacifistEnabled) : cfg;
            try { System.IO.File.WriteAllText(ModeFile, RunType); } catch { }
            UpdatePhase();
            Plugin.Log((continuing ? "Continuing run" : "New run") + " - type: " + RunType + " (phase " + Mode + ") | " + Campaign.Summary());
        }

        /// <summary>
        /// Phase of the current step:
        ///  early     = army1 (day 1: 8 archers) -> feast (10th deer on day 4) -> acre (clearing until day 7) -> master
        ///  challenge = fire3 (no camp until day 3) -> pacifist (no kills until day 6, no coin on the ground until day 8) -> master
        ///  main      = master (record defence + economy + portal assault)
        /// </summary>
        void UpdatePhase()
        {
            var am = Managers.achievements;
            int dayC = am != null && am.counters != null ? am.counters[1] : GameState.Day;
            string phase = "master";
            if (RunType == "main" && Campaign.Missing("SURVIVED_UNTIL_DAY_100")) phase = "survive";   // pure record strategy for Day C
            else if (RunType == "main" && dayC <= 2 && BootDays && !(_bootDone = _bootDone || GameState.Coins >= PurseCap)) phase = "boot";   /* boot only recruits/arms: 49 coins piled up by day 3 and spilled out of the bag - rich = hand over to the main logic */   // days 0-2: loot chests, recruit, bows (army1 logic) - guide: archers first
            if (RunType == "early")
            {
                if (dayC == 0 && Campaign.Missing(Campaign.FirstDay)) phase = "army1";   // tested: 8 archers at the end of day counter 1 do not count - only day counter 0
                else if (dayC <= 3 && Campaign.Missing(Campaign.FourthDay)) phase = "feast";
                else if (dayC <= 6 && Campaign.Missing(Campaign.Acre)) phase = "acre";
            }
            else if (RunType == "challenge")
            {
                bool fireLit = am != null && am.flags != null && am.flags[3];
                if (dayC < 2 && !fireLit && Campaign.Missing(Campaign.ThirdDay)) phase = "fire3";
                else if (dayC < 8 && (Campaign.Missing(Campaign.FifthDays) || Campaign.Missing(Campaign.EighthDay))) phase = "pacifist";
            }
            if (phase != Mode) { if (Mode != null) Plugin.Log("Phase: " + Mode + " -> " + phase); Mode = phase; }
        }

        /// <summary>Special runs end as soon as none of their achievements is reachable any more (only in auto).</summary>
        void CheckRunEnd()
        {
            if (NormalizeRunType(ConfigMode) != "auto" || _newGameAt > 0f) return;
            var am = Managers.achievements; if (am == null || am.flags == null) return;
            int dayC = am.counters[1];
            if (RunType == "main")
            {
                // assault phase: once the last open "Safe in X" day has passed nothing more can be won in this run -> next attempt
                // hopeless pace for the open "Safe in X": the last portal must fall ~5 days before X (dead-portal queues drain)
                if (Mode == "master" && SafeTargetDay() > 0 && SafeTargetDay() <= 30)
                {
                    int dead = 0; foreach (var po in AllPortals()) { var dm = po.GetComponent<Damageable>(); if (!po.outerSpawner && dm != null && dm.hitPoints <= 0) dead++; }
                    int killed = Mathf.Max(dead, 4 - LiveInnerPortals());
                    if ((dayC > 22 && killed == 0) || (dayC > 24 && killed < 2) || (dayC > 27 && killed < 3))   /* 2 portals: keep going to day 26 (breach escape now survives the late days) */   /* blitz: muster first, portals fall later but faster */
                    {
                        Plugin.Log("Run finished (pace: day " + dayC + ", portals destroyed " + killed + " - Safe in " + SafeTargetDay() + " out of reach) -> new game");
                        _newGameAt = Time.unscaledTime + 6f;
                        return;
                    }
                }
                if (Mode == "master" && SafeTargetDay() > 0 && dayC > SafeTargetDay() && !Campaign.Missing("SURVIVED_UNTIL_DAY_100"))
                {
                    Plugin.Log("Run finished (assault, day " + dayC + ", portals left) -> new game");
                    _newGameAt = Time.unscaledTime + 6f;
                }
                return;
            }
            bool possible;
            // user: First Day Army first - while it is missing, every early run is a fast day-0 attempt (no feast days)
            bool firstDayFocus = FirstDayFocus && Campaign.Missing(Campaign.FirstDay);   // user 2026-11-07: Feast first now
            if (RunType == "early")
                possible = (dayC == 0 && Campaign.Missing(Campaign.FirstDay))
                        || (!firstDayFocus && dayC <= 3 && am.counters[4] < 10 && Campaign.Missing(Campaign.FourthDay))
                        || (!firstDayFocus && dayC <= 6 && Campaign.Missing(Campaign.Acre));
            else
                possible = (dayC <= 2 && Campaign.Missing(Campaign.ThirdDay) && !(am.flags[3] && dayC < 2))
                        || (dayC < 6 && am.counters[5] == 0 && Campaign.Missing(Campaign.FifthDays))
                        || (dayC < 8 && !am.flags[5] && Campaign.Missing(Campaign.EighthDay));
            if (possible) return;
            Plugin.Log("Run finished (" + RunType + ", day counter " + dayC + ") -> new game | " + Campaign.Summary());
            Campaign.Fail(RunType);      // counts attempts; auto moves on once everything of this type is unlocked or after too many tries
            _newGameAt = Time.unscaledTime + 6f;   // let unlock coroutines finish first
        }

        public void Think()
        {
            ThinkInner();
            if (Status != _lastLogged)
            {
                _lastLogged = Status;
                Plugin.Log(string.Format("[d{0} h{1:0.0} c{2} x{3:0}] {4}", GameState.Day, GameState.Hour, GameState.Player != null ? GameState.Coins : -1, GameState.Player != null ? GameState.PX : 0f, Status));
            }
        }

        int _lastDaySeen = -1;
        void ThinkInner()
        {
            _safeMode = false;
            // stuck guard: a recruitment tap must cost a coin; otherwise pause recruiting
            if (_coinsAtTap >= 0 && GameState.Player != null)
            {
                if (GameState.Coins >= _coinsAtTap) { _tapFails++; if (_tapFails >= 3) { _noRecruitUntil = Time.time + 120f; _tapFails = 0; Plugin.Log("Recruiting does not work - pausing"); } }
                else _tapFails = 0;
                _coinsAtTap = -1;
            }
            int dNow = GameState.Day;
            if (dNow < _lastDaySeen || _lastDaySeen < 0) { _lastCastleUpgradeDay = -1; _cooldown.Clear(); _mapChecked = false; _bootDone = false; _mainSide = 0; _blitz = false; _merLogged = false; _merDone = false; _merPaidAt = -1f; _mainMapChecked = false; ChooseModeForRun(_lastDaySeen < 0 && dNow > 0); }
            if (dNow != _lastDaySeen && Managers.achievements != null && Managers.achievements.flags != null)
            {
                var am = Managers.achievements;
                int begs = UnityEngine.Object.FindObjectsOfType<Beggar>().Length, peas = UnityEngine.Object.FindObjectsOfType<Peasant>().Length;
                int arcs = UnityEngine.Object.FindObjectsOfType<Archer>().Length, wrks = UnityEngine.Object.FindObjectsOfType<Worker>().Length, kns = UnityEngine.Object.FindObjectsOfType<Knight>().Length;
                Plugin.Log(string.Format("== POP day {0}: beggars {1} peasants {2} archers {3} (made {4}) workers {5} knights {6} coins {7}{8}", dNow, begs, peas, arcs, am.counters[3], wrks, kns, GameState.Player != null ? GameState.Coins : -1,
                    " | bunnies " + UnityEngine.Object.FindObjectsOfType<Bunny>().Length + " tallGrass " + GrassCount() +
                    (PortalsAllDestroyed() ? " | PORTALS DESTROYED, finalWave=" + (Managers.enemies != null && Managers.enemies.finalWaveSpawned) + " enemies=" + UnityEngine.Object.FindObjectsOfType<Enemy>().Length + " bosses=" + UnityEngine.Object.FindObjectsOfType<Boss>().Length + " ogres=" + UnityEngine.Object.FindObjectsOfType<Ogre>().Length : "")));
                // destroyed portals that do not crumble keep "PortalsDestroyed" from being set: log their state
                foreach (var po in AllPortals())
                {
                    var dm = po.GetComponent<Damageable>();
                    if (dm == null || dm.hitPoints > 0) continue;
                    var q = Acc.Get<object>(po, "_spawnQueue") as System.Collections.ICollection;
                    Plugin.Log("DEAD PORTAL x" + po.transform.position.x.ToString("0") + " outer=" + po.outerSpawner + " opened=" + Acc.Get<bool>(po, "_opened")
                        + " crumbleAfterSpawn=" + Acc.Get<bool>(po, "_crumbleAfterSpawn") + " closeAfterSpawn=" + Acc.Get<bool>(po, "_closeAfterSpawn")
                        + " queue=" + (q != null ? q.Count.ToString() : "?") + " isDead=" + dm.isDead + " active=" + po.isActiveAndEnabled
                        + " finalWave=" + (Managers.enemies != null && Managers.enemies.finalWaveSpawned)
                        + " enemies=" + UnityEngine.Object.FindObjectsOfType<Enemy>().Length + PortalFields(po) + EnemyMgrFields());
                }
                Plugin.Log(string.Format("== Day {0} (mode {1}) Flags: FreeWall={2} LitFire={3} Galloped={4} CoinOnGround={5} PortalsDestroyed={6} | Archers={7} Deer={8} Kills={9} Land={10}",
                    dNow, Mode, am.flags[2], am.flags[3], am.flags[4], am.flags[5], am.flags[7], am.counters[3], am.counters[4], am.counters[5], am.counters[7]));
            }
            _lastDaySeen = dNow;
            if (_newGameAt > 0f && Time.unscaledTime >= _newGameAt && Managers.game != null)
            {
                _newGameAt = -1f; _lastDaySeen = -1;
                _pl.Queue.Clear();
                Acc.Call(Managers.game, "Restart");
                Status = "New game"; Push("wait 3"); return;
            }
            var game = Managers.game;
            var p = GameState.Player;
            if (game == null || p == null) { Status = "no game"; return; }
            if ((int)game.gameState == 3)
            {
                if (_gameOverAt < 0) _gameOverAt = Time.unscaledTime;
                if (AutoRestart && Time.unscaledTime - _gameOverAt > 10f && RunType != "main" && !_failCounted) { Campaign.Fail(RunType); _failCounted = true; }
                if (AutoRestart && Time.unscaledTime - _gameOverAt > 10f) { _failCounted = false; _gameOverAt = -1; Runs++; Status = "Restart (attempt " + (Runs + 1) + ")"; _pl.Queue.Clear(); Acc.Call(game, "Restart"); return; }
                Status = "Game Over"; Push("wait 1"); return;
            }
            _gameOverAt = -1;
            if ((int)game.gameState == 1)
            {
                // the intro waits for a real stick movement (read directly from Rewired) -> trigger it ourselves
                Acc.Call(game, "AbortIntroAndTutorial");
                Status = "Skip intro"; Push("wait 1"); return;
            }
            if ((int)game.gameState != 2) { Status = "waiting (" + game.gameState + ")"; Push("wait 1"); return; }
            if (!p.hasCrown)
            {
                // the crown can lie on the ground (day 22: the game went on for days without it) -> fetch it
                Transform best = null; float bd = 1e6f; var sb = new System.Text.StringBuilder();
                foreach (var t in UnityEngine.Object.FindObjectsOfType<Transform>())
                {
                    if (t.name.IndexOf("rown", System.StringComparison.OrdinalIgnoreCase) < 0 || t.IsChildOf(p.transform) || t.GetComponent<RectTransform>() != null) continue;
                    if (_crownLogAt < Time.time) sb.Append(" " + t.name + "@" + t.position.x.ToString("0") + "/" + t.position.y.ToString("0"));
                    float d = Mathf.Abs(t.position.x - GameState.PX);
                    if (d < bd) { bd = d; best = t; }
                }
                if (_crownLogAt < Time.time) { _crownLogAt = Time.time + 60f; Plugin.Log("CROWN candidates:" + sb); }
                if (best != null) { Status = "Crown lost: fetch it at x" + best.position.x.ToString("0"); Push("goto " + F(best.position.x) + " 0.3 20"); return; }
                Status = "Crown lost!"; Push("wait 1"); return;
            }

            var k = Managers.kingdom;
            int day = GameState.Day;
            UpdatePhase();
            CheckRunEnd();
            // before the mode dispatch: the boot phase (days 0-2) always returned first, so the map check never ran in main runs
            if (RunType == "main" && GameState.Player != null && (int)Managers.game.gameState == 2 && GameState.Day == 0 && MainMapCheck()) return;
            if (Mode == "pacifist") { ThinkPacifist(); return; }
            if (Mode == "army1") { ThinkArmy1(false); return; }   // black horse tested: 3 coins missing elsewhere, no gain
            if (Mode == "boot") { if (GameState.Player != null && (int)Managers.game.gameState == 2 && HorseStep()) return; ThinkArmy1(false, true); return; }
            if (Mode == "feast") { ThinkArmy1(true); return; }   // feast: maximum archers early - they hunt deer on their own in safe daytime
            if ((Mode == "survive" || Mode == "master") && GameState.Player != null && (int)Managers.game.gameState == 2 && HorseStep()) return;
            if (Mode == "master" && GameState.Player != null && (int)Managers.game.gameState == 2)
            {
                TrackCharge();
                DeadPortalTrace();
                if (AvoidIntruder()) return;   // first: a boss inside the walls at dawn took the coins while "saving for shield" ran (day 23); it only ran after all saving/assault steps
                FinalWaveDiag();
                if (SweepNearCoins()) return;
                if (NightTowers()) return;
                if (NightShop()) return;
                if (IdleBows()) return;
                bool chargeWindow = Managers.kingdom.isDaytime && GameState.Hour < 7.5f && KnightReady();   // dawn belongs to the charge: day 18 h5.2 a tower was paid, at h12 it was "too late, wait for dawn"
                if (!chargeWindow && OverflowSpend()) return;
                try { if (!chargeWindow && Graze()) return; } catch (System.Exception e) { if (Time.time >= _grazeErrAt) { _grazeErrAt = Time.time + 60f; Plugin.Log("Graze error (skipped): " + e.Message); } }
                // castle chest: refilled every morning (5-7 coins at castle 0-3). The saving/assault steps below always returned
                // before LegacyBrain's chest step, so it was emptied once per run (ledger: ~5 coins/day income on days 5-8).
                if (Managers.kingdom.isDaytime && GameState.Hour < Managers.kingdom.dayEnd - 3f && GameState.Coins < PurseCap)   // full purse: the chest keeps its coins
                    foreach (var ch in AllChests())
                    {
                        float cx = ch.transform.position.x;
                        if (ch.isEmpty || !ch.gameObject.activeInHierarchy || OnCooldown(ch.GetInstanceID()) || Mathf.Abs(cx - Managers.kingdom.campfirePosition) > 40f) continue;
                        Cool(ch.GetInstanceID(), 120f); Status = "Castle chest (" + ch.coins + ")"; Push("goto " + F(cx) + " 0.3 15"); Push("wait 2"); return;
                    }
                // master = record-run defence (LegacyBrain) + portal assault steps on top
                var kk = Managers.kingdom;
                int d = GameState.Day; float hr = GameState.Hour, pxx = GameState.PX, hm = kk.campfirePosition;
                int bud = GameState.Coins - ((Managers.achievements != null && Managers.achievements.flags != null && Managers.achievements.flags[7]) ? 8 : (d >= 10 || (d >= 1 && hr >= kk.dayEnd - 8f)) ? 4 : 0);   // final wave: 8 (day-28 game over with 2 coins at the fire)   // crown guard: a hit with an empty purse costs the crown (day-24 game over)
                int arch = UnityEngine.Object.FindObjectsOfType<Archer>().Length;
                // track boss nights: the morning after one is the recovery day (forum tip: best time for an assault)
                if (!kk.isDaytime || hr >= kk.dayEnd - 1f) { foreach (var bo in UnityEngine.Object.FindObjectsOfType<Boss>()) { var be = bo.GetComponent<Enemy>(); if (be != null && IsLiveEnemy(be)) _bossNightDay = hr < 12f ? d - 1 : d; } }
                bool night = hr >= kk.dayEnd - 1.5f || !kk.isDaytime;
                var en = NearestEnemy(pxx);
                bool danger = en != null && Mathf.Abs(en.transform.position.x - pxx) < 12f && !WallBetween(pxx, en.transform.position.x);
                _armyFirst = false;
                // assault only once the defence is solid (the castle rush + shields cost ~40 coins)
                bool ready = (d >= 12 && (arch >= 15 || UnityEngine.Object.FindObjectsOfType<Knight>().Length > 0)) || d >= 20 || (TenthRush && d >= 4 && arch >= 8);   // a knight waiting for the 15th archer wasted days 11-15
                if (!night && DrainStep(hm, hr, pxx)) return;
                if (ready && !night && !danger && AssaultStep(UnityEngine.Object.FindObjectsOfType<Payable>(), d, hr, bud, arch, hm, pxx)) return;
                if (!night && !danger && TourStep()) return;
            }
            // (master now shares the survival basis below; economy/defence extras are no longer used)
            // survival: stone walls decide late survival (L3/L4 = 200/300 HP vs 50 HP). Follow a wall schedule and save for
            // the next step during the day if needed; otherwise the record strategy plays as usual.
            if ((Mode == "survive" || Mode == "master") && GameState.Player != null && (int)Managers.game.gameState == 2 && AvoidIntruder()) return;
            // income: farms + merchant (archers barely hunt in the late game - waves keep the kingdom "unsafe")
            if ((Mode == "survive" || Mode == "master") && GameState.Player != null && (int)Managers.game.gameState == 2 && GameState.Day >= 5 && UseFarms && UnityEngine.Object.FindObjectsOfType<Archer>().Length >= 10 && EconomyStep()) return;
            if ((Mode == "survive" || Mode == "master") && GameState.Player != null && (int)Managers.game.gameState == 2 && WallSchedule()) return;
            if ((Mode == "survive" || Mode == "master") && GameState.Player != null && (int)Managers.game.gameState == 2 && GrassStep()) return;
            if (Mode == "survive" || Mode == "master" || Mode == "feast")
            {
                if (_legacy == null) _legacy = new LegacyBrain(_pl);
                _legacy.ThinkInner();
                Status = _legacy.Status; _safeMode = false;
                return;
            }
            float hour = GameState.Hour;
            float px = GameState.PX;
            int coins = GameState.Coins;
            float home = k.campfirePosition;
            float leftSafe = WallEdge(-1, home), rightSafe = WallEdge(1, home);

            // ---------- 1. safety ----------
            // night = not daytime; only exception: the very first morning (no enemies exist yet)
            bool evening = hour >= k.dayEnd - 1.5f - Mathf.Max(0f, Mathf.Abs(GameState.PX - k.campfirePosition) - 15f) / 30f ||   /* far out: leave earlier (gallop ~35 units per game hour); day 5 game over 127 out at dusk */ (!k.isDaytime && !(day == 0 && hour < 12f));
            bool dawn = false;
            Enemy nearest = NearestEnemy(px);
            if (nearest != null && Mathf.Abs(nearest.transform.position.x - px) < 18f && !Between(px, leftSafe, rightSafe))
            {
                Status = "Fleeing enemy"; _safeMode = true;
                Push("goto " + F(home) + " 2 20"); return;
            }
            if (nearest != null && Mathf.Abs(nearest.transform.position.x - px) < 7f && !WallBetween(px, nearest.transform.position.x))
            {
                float ex = nearest.transform.position.x;
                float away = px + (px > ex ? 12f : -12f);
                Status = "Dodging"; _safeMode = true;
                Push("walkto " + F(away) + " 1"); return;
            }
            // ON_THE_SECOND_DAY: castle level 2 while the achievement day counter is still 1 (until dawn of day 2)
            if (GiftCastleDue(px, home, coins)) return;

            if (evening || (dawn && nearest != null && Mathf.Abs(nearest.transform.position.x - home) < 40f))
            {
                _safeMode = true;
                if (Mathf.Abs(px - home) > 3f) { Status = "Evening: going home"; Push("goto " + F(home + 1.5f) + " 1 20"); return; }
                // at night: grab coins that fall inside the walls, otherwise wait by the fire
                var nc = NearestCoin(px, leftSafe + 1f, rightSafe - 1f);
                if (nc != null && Mathf.Abs(nc.transform.position.x - px) < 8f) { Status = "Night: coin"; Push("walkto " + F(nc.transform.position.x) + " 0.3"); return; }
                Status = "Night: at the fire"; Push("wait 2"); return;
            }

            // ---------- 2. campfire first, then chest & coins ----------
            var payables0 = UnityEngine.Object.FindObjectsOfType<Payable>();
            var fire = Find(payables0, x => x is PayableUpgrade && x.name.StartsWith("Castle0") && SafeCanPay(x));
            if (fire != null && Mode == "fire3" && day < 2)
            {
                // no kingdom yet: collect coins near the camp site, evade enemies, otherwise wait
                var c0 = NearestCoin(px, fire.transform.position.x - 30f, fire.transform.position.x + 30f);
                if (c0 != null && k.isDaytime) { Status = "Fire run: collect coins"; Push("walkto " + F(c0.transform.position.x) + " 0.3 20"); return; }
                var en = NearestEnemy(px);
                if (en != null && Mathf.Abs(en.transform.position.x - px) < 14f)
                {
                    float ex = en.transform.position.x;
                    Status = "Fire run: dodge"; _safeMode = true;
                    Push("walkto " + F(px + (px > ex ? 15f : -15f)) + " 1 6"); return;
                }
                Status = "Fire run: wait for day 3"; Push("walkto " + F(fire.transform.position.x) + " 2 10"); return;
            }
            if (fire != null && coins >= fire.price) { Status = "Light campfire"; PayAt(fire); return; }
            bool fireLit = fire == null && Find(payables0, x => x.name.StartsWith("Castle0")) == null;
            foreach (var ch in AllChests())
            {
                if (!fireLit) break;
                float cx = ch.transform.position.x;
                if (!ch.isEmpty && !OnCooldown(ch.GetInstanceID()) && cx > leftSafe - 70f && cx < rightSafe + 70f && hour < k.dayEnd - 4f) { Cool(ch.GetInstanceID(), 120f); /* the castle chest refills every morning (5-7 coins at castle 0-3) - a run-long cooldown left it full from day 3 on */ Status = "Chest"; Push("goto " + F(cx) + " 0.3"); Push("wait 2"); return; }
            }
            var coin = NearestCoin(px, leftSafe - 25f, rightSafe + 25f);
            if (coin != null && Mathf.Abs(coin.transform.position.x - px) < 30f)
            {
                Cool(coin.GetInstanceID(), 20f); /* one attempt per coin - unreachable coins are ignored afterwards */
                Status = "Pick up coin"; Push("goto " + F(coin.transform.position.x) + " 0.3 20"); return;
            }

            var payables = UnityEngine.Object.FindObjectsOfType<Payable>();
            int peasants = UnityEngine.Object.FindObjectsOfType<Peasant>().Length;
            int workers = UnityEngine.Object.FindObjectsOfType<Worker>().Length, archers = UnityEngine.Object.FindObjectsOfType<Archer>().Length;

            // ---------- 2b. walls on both sides have top priority (incl. rebuilding wrecks) ----------
            if (workers > 0)
            {
                int lw = WallsOnSide(-1, home), rw = WallsOnSide(1, home);
                if (lw == 0 || rw == 0)
                {
                    int side = lw == 0 ? -1 : 1;
                    if (lw == 0 && rw == 0) side = px < home ? -1 : 1;
                    var w0 = WallSpotOnSide(payables, home, side);
                    if (w0 != null && coins >= w0.price) { Status = "First wall " + (side < 0 ? "left" : "right"); PayAt(w0); return; }
                }
            }

            // ---------- 3. budget ----------
            var castleAny = Find(payables, x => x is PayableUpgrade && x.name.StartsWith("Castle") && !x.name.StartsWith("Castle0"));
            int reserve = 0;
            // coins in the purse are the buffer against hits at night (coins get knocked out before the crown)
            if (day >= 1 && hour >= k.dayEnd - 8f) reserve = 4;
            if (GiftPending() && castleAny != null) reserve = Mathf.Max(reserve, castleAny.price);
            int budget = coins - reserve;
            bool acrePhase = (AcreRun || Mode == "acre") && day <= 6 && (k.rightForest - k.leftForest) < AcreTarget + 5f;
            int archerCap = PreCastleArcherCap(Mathf.Min(40, 6 + 3 * day));
            // army first: archers are income (hunting) and defence; extras only when the army is big enough or money piles up
            _armyFirst = archers < Mathf.Min(archerCap, 30) * 0.75f && budget < 12;

            // shops
            int toolsOnDisplay = 0;
            PayableShop bowShop = null, hammerShop = null, scytheShop = null;
            foreach (var py in payables)
            {
                var sh = py as PayableShop;
                if (sh == null) continue;
                toolsOnDisplay += sh.GetItemCount();
                if (sh.name.Contains("Bow")) bowShop = sh; else if (sh.name.Contains("Hammer")) hammerShop = sh; else if (sh.name.Contains("Scythe")) scytheShop = sh;
            }
            int farmers = UnityEngine.Object.FindObjectsOfType<Farmer>().Length;

            // ---------- 3a. acre run: clearing has priority right after the first tools ----------
            if (Mode == "acre" && acrePhase && workers > 0 && archers >= 2 && budget >= 1 && !(peasants > toolsOnDisplay && workers < 6))
            {
                var tree = EdgeTree(payables, k);
                if (tree != null) { Status = "Acre: chop tree (gap " + (k.rightForest - k.leftForest).ToString("0") + "/" + AcreTarget + ")"; PayAt(tree); return; }
            }

            // ---------- 3b. assault phase: stone tech, castle up to shields, knights, charges ----------
            if (AssaultStep(payables, day, hour, budget, archers, home, px)) return;

            // ---------- 4. tools for idle peasants (archers capped, workers for building/clearing) ----------
            if (peasants > toolsOnDisplay)
            {
                bool farmExists = false;
                foreach (var fh in UnityEngine.Object.FindObjectsOfType<Farmhouse>()) if (fh.level > 0) farmExists = true;
                PayableShop shop = null; string what = "";
                if (archers < 1 && bowShop != null) { shop = bowShop; what = "bow"; }
                else if (workers < 1 && hammerShop != null) { shop = hammerShop; what = "hammer"; }
                else if (archers < 2 && bowShop != null) { shop = bowShop; what = "bow"; }
                else if (workers < WorkerTarget(day, archers, acrePhase) && hammerShop != null) { shop = hammerShop; what = "hammer"; }
                else if (scytheShop != null && farmExists && farmers < 6) { shop = scytheShop; what = "scythe"; }
                else if (archers < archerCap && bowShop != null) { shop = bowShop; what = "bow"; }
                if (shop != null && SafeCanPay(shop) && budget >= shop.price)
                {
                    Status = "Buy tool: " + what + " (archers " + archers + ", workers " + workers + "/" + WorkerTarget(day, archers, acrePhase) + ", hammerShop " + (hammerShop != null) + ")";
                    PayAt(shop); return;
                }
            }

            // ---------- 5. castle (achievement timing handled above; later when affordable: lvl 4 = stone walls) ----------
            var castle = Find(payables, x => x is PayableUpgrade && x.name.StartsWith("Castle") && SafeCanPay(x));
            bool wallsOk = WallsOnSide(-1, home) > 0 && WallsOnSide(1, home) > 0;
            if (castle != null && !GiftPending() && day >= 2 && wallsOk && archers >= 8 && budget >= castle.price + 2)
            {
                Status = "Castle upgrade (" + castle.name.Replace("(Clone)", "") + ", " + castle.price + ")";
                PayAt(castle); return;
            }

            // ---------- 6. clear forest for the acre achievement (days 1-6) ----------
            float gap = k.rightForest - k.leftForest;
            if (acrePhase && workers > 0 && budget >= 1 && archers >= 2)
            {
                var tree = EdgeTree(payables, k);
                if (tree != null) { Status = "Chop tree (gap " + gap.ToString("0") + ")"; PayAt(tree); return; }
            }

            // ---------- 7. strengthen walls, then towers ----------
            if (archers >= 8 && budget >= 3 && !_armyFirst)
            {
                var up = Find(payables, x => x is PayableUpgrade && IsBuiltWall(x) && SafeCanPay(x) && x.price <= budget, home);
                if (up != null) { Status = "Upgrade wall (" + up.price + ")"; PayAt(up); return; }
                var tower = Find(payables, x => x is PayableUpgrade && x.name.StartsWith("Tower") && SafeCanPay(x) && x.price <= budget && Between(x.transform.position.x, leftSafe - 1f, rightSafe + 1f), home);
                if (tower != null && UseTowers) { Status = "Build tower (" + tower.price + ")"; PayAt(tower); return; }
            }

            // ---------- 8. more walls further out ----------
            var wall = InnerWallSpot(payables, home);
            if (wall != null && budget >= wall.price + 1 && archers >= 6)
            {
                Status = "Build wall";
                PayAt(wall); return;
            }

            // ---------- 8c. farms (income) before more recruits once there is a decent army ----------
            if (archers >= 10 && budget >= 6)
            {
                var farm = Find(payables, x => x is PayableUpgrade && x.name.StartsWith("Farmhouse") && SafeCanPay(x) && Between(x.transform.position.x, leftSafe - 2f, rightSafe + 2f), home);
                if (farm != null) { Status = "Farm (" + farm.price + ")"; PayAt(farm); return; }
            }

            // ---------- 9a. recruit beggars (only while the army is below the cap) ----------
            int army = archers + workers + farmers;
            if (Time.time >= _noRecruitUntil && budget >= 2 && peasants < 2 && hour < k.dayEnd - 4f && (army < archerCap + WorkerTarget(day, archers, acrePhase) + 3 || (Mode == "master" && CastleLevelNow() >= 5 && UnityEngine.Object.FindObjectsOfType<Knight>().Length < KnightGoal)))   /* muster: shields on display need peasants - cap 24 + 5 workers + farmers blocked every recruit d10-21, 0 knights */
            {
                // reach: 35 beyond the walls, but at least 60 around the fire while there is time left today
                float reach = hour < k.dayEnd - 10f ? 150f : (hour < k.dayEnd - 7f ? 100f : 35f);   /* far camps only in the morning */
                var b = NearestBeggar(px, Mathf.Min(leftSafe - 35f, home - reach), Mathf.Max(rightSafe + 35f, home + reach));
                if (b != null)
                {
                    Status = "Recruit beggar";
                    float bx = b.transform.position.x;
                    Cool(b.GetInstanceID(), 8f);
                    _lastTap = Time.time; _coinsAtTap = coins;
                    Push("walkto " + F(bx) + " 0.8 25"); Push("tap 1"); Push("wait 2.5"); return;
                }
            }

            // ---------- 9b. farms + trees for income ----------

            if (workers > 0 && budget >= 3 && !acrePhase && gap < 200f)
            {
                var tree = EdgeTree(payables, k);
                if (tree != null) { Status = "Chop tree (gap " + gap.ToString("0") + ")"; PayAt(tree); return; }
            }

            // ---------- 9. patrol to collect taxes ----------
            Status = "Patrol (collect taxes)";
            float target = px < home ? rightSafe - 1f : leftSafe + 1f;
            Push("walkto " + F(target) + " 1");
        }

        // ---------------- pacifist run: FOR_FIVE_DAYS (no kills until day 5) + ON_THE_EIGTH_DAY (no dropped coin until day 7) ----------------
        void ThinkPacifist()
        {
            // FOR_FIVE_DAYS: no kill until day counter 5 -> no bows before that (walls + workers only)
            // ON_THE_EIGTH_DAY: no player coin may touch the ground until day counter 7 -> recruit only by handing the
            //   coin straight to a beggar (stand right over him), never get hit (coins knocked out of the purse count too)
            var k = Managers.kingdom; var am = Managers.achievements;
            float px = GameState.PX, home = k.campfirePosition, hour = GameState.Hour;
            int coins = GameState.Coins, dayC = am != null ? am.counters[1] : GameState.Day;
            bool noKillPhase = dayC < 5 && Campaign.Missing(Campaign.FifthDays);
            var payables = UnityEngine.Object.FindObjectsOfType<Payable>();
            float l = WallEdge(-1, home), r = WallEdge(1, home);
            bool walled = WallsOnSide(-1, home) > 0 && WallsOnSide(1, home) > 0;
            bool night = !k.isDaytime || hour >= k.dayEnd - 1.5f;
            _safeMode = true;

            // 1. danger: enemy without a wall in between -> move away (inside the walls if possible)
            var e = NearestEnemy(px);
            if (e != null && Mathf.Abs(e.transform.position.x - px) < 14f && !WallBetween(px, e.transform.position.x))
            {
                float ex = e.transform.position.x;
                float lo = walled ? l + 1f : PortalLimit(-1), hi = walled ? r - 1f : PortalLimit(1);
                float target = Mathf.Clamp(px + (px > ex ? 12f : -12f), lo, hi);
                Status = "Pacifist: dodge"; Push("goto " + F(target) + " 1 2"); return;
            }
            // 2. night: stay by the fire behind the walls
            if (night) { Status = "Pacifist: night at the fire"; if (Mathf.Abs(px - home) > 2f) Push("goto " + F(home) + " 1 6"); else Push("wait 1"); return; }

            // 3. fire, coins/chests (not dropped by us)
            var fire = Find(payables, x => x is PayableUpgrade && x.name.StartsWith("Castle0") && SafeCanPay(x));
            if (fire != null && coins >= fire.price) { Status = "Pacifist: light fire"; PayAt(fire); return; }
            foreach (var ch in AllChests())
            {
                float cx = ch.transform.position.x;
                if (!ch.isEmpty && !OnCooldown(ch.GetInstanceID()) && Mathf.Abs(cx - home) < 40f) { Cool(ch.GetInstanceID(), 120f); Status = "Pacifist: chest"; Push("goto " + F(cx) + " 0.3 10"); Push("wait 1"); return; }
            }
            var coin = NearestCoin(px, home - 40f, home + 40f);
            if (coin != null && !coin.droppedByPlayer) { Cool(coin.GetInstanceID(), 20f); Status = "Pacifist: coin"; Push("walkto " + F(coin.transform.position.x) + " 0.3 10"); return; }

            int peasants = UnityEngine.Object.FindObjectsOfType<Peasant>().Length;
            int workers = UnityEngine.Object.FindObjectsOfType<Worker>().Length, archers = UnityEngine.Object.FindObjectsOfType<Archer>().Length;
            int onDisplay = 0; PayableShop bow = null, hammer = null;
            foreach (var py in payables) { var sh = py as PayableShop; if (sh == null) continue; onDisplay += sh.GetItemCount(); if (sh.name.Contains("Bow")) bow = sh; else if (sh.name.Contains("Hammer")) hammer = sh; }

            // 4. tools: hammers (walls) - bows only after the no-kill phase
            if (peasants > onDisplay)
            {
                PayableShop shop = (workers < 3 || noKillPhase) ? hammer : bow;
                if (shop != null && SafeCanPay(shop) && coins >= shop.price) { Status = "Pacifist: buy " + (shop == hammer ? "hammer" : "bow"); PayAt(shop); return; }
            }
            // 5. castle upgrades (bigger daily chest = the only income without archers), walls x2 per side, upgrades
            var castleUp = Find(payables, x => x is PayableUpgrade && x.name.StartsWith("Castle") && !x.name.StartsWith("Castle0") && SafeCanPay(x));
            if (castleUp != null && walled && coins >= castleUp.price + 1) { Status = "Pacifist: castle " + castleUp.name.Replace("(Clone)", ""); PayAt(castleUp); return; }
            if (workers > 0)
            {
                for (int need = 1; need <= 2; need++)
                for (int side = -1; side <= 1; side += 2)
                {
                    if (WallsOnSide(side, home) >= need) continue;
                    var w = WallSpotOnSide(payables, home, side);
                    if (w != null && coins >= w.price) { Status = "Pacifist: wall " + (side < 0 ? "left" : "right"); PayAt(w); return; }
                }
                var up = Find(payables, x => x is PayableUpgrade && IsBuiltWall(x) && SafeCanPay(x) && x.price <= coins - 2, home);
                if (up != null) { Status = "Pacifist: upgrade wall"; PayAt(up); return; }
            }
            // 6. recruit by hand-over (never let the coin touch the ground)
            if (coins >= 2 && peasants + workers + archers < (noKillPhase ? 3 : 12) && hour < k.dayEnd - 5f)
            {
                var b = NearestBeggar(px, home - 70f, home + 70f);
                if (b != null)
                {
                    Cool(b.GetInstanceID(), 10f); _lastTap = Time.time;
                    Status = "Pacifist: hand coin to beggar";
                    Push("walkto " + F(b.transform.position.x) + " 0.3 25"); Push("handtap " + b.GetInstanceID()); Push("wait 2"); return;
                }
            }
            Status = "Pacifist: waiting (day counter " + dayC + ", kills " + (am != null ? am.counters[5] : -1) + ", dropped " + (am != null && am.flags[5]) + ")";
            if (Mathf.Abs(px - home) > 3f) Push("walkto " + F(home) + " 1 6"); else Push("wait 1");
        }

        // ---------------- main: reroll maps with portals close to the camp (forum: "restart bad maps") ----------------
        int _mainRerolls; bool _mainMapChecked;
        public float MinPortalDistance = 90f;   // seed 73147089 (archer statue 80, portals 94/126, farthest 170) - the only kind of map with a near archer statue in 340 rolls
        public float MaxArcherStatueDistance = 100f;
        bool MainMapCheck()
        {
            _farmWallTrees = 0;   // new run
            if (_mainMapChecked || NormalizeRunType(ConfigMode) == "main" && false) return false;
            _mainMapChecked = true;
            var k = Managers.kingdom; float home = k.campfirePosition;
            float left = 1e6f, right = 1e6f, farthest = 0f; int camps = 0;
            foreach (var po in Resources.FindObjectsOfTypeAll<Portal>())
            {
                if (po.outerSpawner || !po.gameObject.scene.IsValid()) continue;   // far portals are inactive
                float d = po.transform.position.x - home;
                if (d < 0) left = Mathf.Min(left, -d); else right = Mathf.Min(right, d);
                farthest = Mathf.Max(farthest, Mathf.Abs(d));
            }
            foreach (var bc in UnityEngine.Object.FindObjectsOfType<BeggarCamp>()) if (Mathf.Abs(bc.transform.position.x - home) < 90f) camps++;
            // stone tech (mason shrine) is needed for castle level 5 = knights: the shrine must be reachable, i.e. closer
            // than the nearest inner portal on its side (with a margin) and not too far
            float shrineD = 1e6f; bool shrineOk = false;
            foreach (var p in UnityEngine.Object.FindObjectsOfType<Payable>())
            {
                if (!p.name.StartsWith("Mason")) continue;
                float d = p.transform.position.x - home;
                float portalD = d < 0 ? left : right;
                if (Mathf.Abs(d) < shrineD) { shrineD = Mathf.Abs(d); shrineOk = Mathf.Abs(d) <= 130f && Mathf.Abs(d) < portalD - 25f; }
            }
            // guides: charge the archer statue before every portal attack -> it must be near (seed 1505016530 had it at 172, behind the portal)
            float archerD = 1e6f;
            foreach (var su in Resources.FindObjectsOfTypeAll<Statue>())
            {
                if (!su.gameObject.scene.IsValid() || !su.name.Contains("Archer")) continue;
                archerD = Mathf.Min(archerD, Mathf.Abs(su.transform.position.x - home));
            }
            bool archerOk = archerD <= MaxArcherStatueDistance;
            Plugin.Log("main map check: archer statue " + archerD.ToString("0") + " (max " + MaxArcherStatueDistance + ")");
            bool good = left >= MinPortalDistance && right >= MinPortalDistance && camps >= 3 && shrineOk && archerOk && farthest <= MaxPortalDistance;   /* portals 170/214 out: knights need 12-15 h march - no charge fits into one day */
            Plugin.Log("main map check: farthest inner portal " + farthest.ToString("0") + " (max " + MaxPortalDistance + ")");
            Plugin.Log(string.Format("main map check: nearest portals L {0:0} / R {1:0}, camps within 90: {2}, mason shrine {3:0} ({4}) -> {5} (reroll {6})", left, right, camps, shrineD, shrineOk ? "ok" : "unreachable", good ? "keep" : "reroll", _mainRerolls));
            if (good) { try { System.IO.File.AppendAllText(System.IO.Path.Combine(Plugin.Dir, "good_seeds.txt"), Patch_LevelSeed.LastSeed + "  farthest " + farthest.ToString("0") + " L " + left.ToString("0") + " R " + right.ToString("0") + " camps " + camps + " shrine " + shrineD.ToString("0") + " archer " + archerD.ToString("0") + "  " + System.DateTime.Now.ToString("yyyy-MM-dd HH:mm") + System.Environment.NewLine); } catch { } }
            if (good || _mainRerolls >= 400) { _mainRerolls = 0; return false; }
            _mainRerolls++; _lastDaySeen = -1; _pl.Queue.Clear();
            Acc.Call(Managers.game, "Restart");
            Status = "main: reroll map"; Push("wait 2"); return true;
        }

        // ---------------- army1: ON_THE_FIRST_DAY (8 archers before the first dawn) ----------------
        /// <summary>All chests incl. far ones (deactivated objects are missed by FindObjectsOfType).</summary>
        static System.Collections.Generic.List<Chest> AllChests()
        {
            var l = new System.Collections.Generic.List<Chest>();
            foreach (var c in Resources.FindObjectsOfTypeAll<Chest>())
                if (c != null && c.hideFlags == HideFlags.None && c.gameObject.hideFlags == HideFlags.None && c.transform.parent != null && c.transform.root.gameObject.activeSelf) l.Add(c);   // parent==null: prefab template "Chest" at x0 (never gives coins)
            return l;
        }
        /// <summary>Knights stay on the side they were created on; once that side has no living inner portal they idle.
        /// Move them to the side where portals remain (the knight walks over to that wall).</summary>
        void RebalanceKnights(float home)
        {
            int aliveL = 0, aliveR = 0; float nearL = 1e6f, nearR = 1e6f;
            foreach (var po in AllPortals())
            {
                var dm = po.GetComponent<Damageable>();
                if (po.outerSpawner || (dm != null && dm.hitPoints <= 0)) continue;
                if (po.transform.position.x < home) aliveL++; else aliveR++;
                float dd = Mathf.Abs(po.transform.position.x - home);
                if (po.transform.position.x < home) nearL = Mathf.Min(nearL, dd); else nearR = Mathf.Min(nearR, dd);
            }
            // stale targets: a knight whose target spawner is already destroyed (or on the other side after a switch) stands
            // forever with _shouldCharge=True (day 26-36: target Portal@134 dead, last portal never charged)
            var fTs = typeof(Knight).GetField("_targetSpawner", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var fTc = typeof(Knight).GetField("_targetCoin", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            foreach (var kn in UnityEngine.Object.FindObjectsOfType<Knight>())
            {
                try
                {
                    var ts = fTs != null ? fTs.GetValue(kn) as Component : null;
                    if (ts == null) continue;
                    var dm = ts.GetComponent<Damageable>();
                    bool dead = dm != null && dm.hitPoints <= 0;
                    bool otherSide = (ts.transform.position.x - home) * (kn.transform.position.x - home) < 0;
                    if (!dead && !otherSide) continue;
                    // point it at the nearest living inner portal on its side (null alone: the game re-picked the dead one)
                    Component live = null; float ld = 1e6f; int ks = kn.transform.position.x < home ? -1 : 1;
                    foreach (var po in AllPortals())
                    {
                        var pdm = po.GetComponent<Damageable>();
                        if (po.outerSpawner || (pdm != null && pdm.hitPoints <= 0) || (po.transform.position.x - home) * ks <= 0) continue;
                        float pd = Mathf.Abs(po.transform.position.x - kn.transform.position.x);
                        if (pd < ld) { ld = pd; live = po.GetComponent(fTs.FieldType); }
                    }
                    fTs.SetValue(kn, live);
                    if (fTc != null) fTc.SetValue(kn, null);
                    Plugin.Log("KNIGHT target reset -> " + (live != null ? "Portal@" + live.transform.position.x.ToString("0") : "none") + " (" + (dead ? "dead" : "other side") + " " + ts.name.Replace("(Clone)", "") + "@" + ts.transform.position.x.ToString("0") + ") x" + kn.transform.position.x.ToString("0"));
                }
                catch (System.Exception ex) { Plugin.Log("KNIGHT target reset failed: " + ex.Message); }
            }
            // one side only has a far portal (>140, no day charge from home) and the other a near one: all knights to the near
            // side (seed 73147089: after -98 fell, 2 of 3 knights stayed left at the 154 portal -> right charge "too late" for 6 days)
            bool farSplit = aliveL > 0 && aliveR > 0 && ((nearL > 140f) != (nearR > 140f));
            if ((aliveL == 0) == (aliveR == 0) && !farSplit) return;
            string target = farSplit ? (nearL > 140f ? "Right" : "Left") : (aliveL == 0 ? "Right" : "Left");
            foreach (var kn in UnityEngine.Object.FindObjectsOfType<Knight>())
            {
                try
                {
                    var bf = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.FlattenHierarchy;
                    System.Reflection.FieldInfo f = null; System.Reflection.PropertyInfo pr = null;
                    for (var t = kn.GetType(); t != null && f == null && pr == null; t = t.BaseType)
                    {
                        f = t.GetField("side", bf) ?? t.GetField("_side", bf);
                        if (f == null) { pr = t.GetProperty("side", bf); if (pr != null && !pr.CanWrite) pr = null; }
                    }
                    object cur = f != null ? f.GetValue(kn) : pr != null ? pr.GetValue(kn, null) : null;
                    if (cur == null) { if (_knightMoveWarned++ == 0) Plugin.Log("KNIGHT move: no writable side member found"); continue; }
                    if (cur.ToString() == target) continue;
                    var ft = f != null ? f.FieldType : pr.PropertyType;
                    if (f != null) f.SetValue(kn, System.Enum.Parse(ft, target)); else pr.SetValue(kn, System.Enum.Parse(ft, target), null);
                    Plugin.Log("KNIGHT moved " + cur + " -> " + target + (farSplit ? " (only a far portal on its side) x" : " (no living portal on its side) x") + kn.transform.position.x.ToString("0"));
                }
                catch (System.Exception ex) { Plugin.Log("KNIGHT move failed: " + ex.Message); }
            }
        }
        /// <summary>Number of living inner portals.</summary>
        static int LiveInnerPortals()
        {
            int n = 0;
            foreach (var po in AllPortals()) { var dm = po.GetComponent<Damageable>(); if (!po.outerSpawner && (dm == null || dm.hitPoints > 0)) n++; }
            return n;
        }
        public int FinalArchers = 16, FinalBank = 10;   // the final wave (70-95 enemies) beat 11-14 archers with no coins twice
        /// <summary>Charge window (7h .. dusk-7h) while a knight could charge: the king should stay home.</summary>
        bool KnightReadyWindow()
        {
            var k = Managers.kingdom; float h = GameState.Hour;
            if (k == null || !k.isDaytime || h < 6f || h >= k.dayEnd - 7f) return false;
            foreach (var kn in UnityEngine.Object.FindObjectsOfType<Knight>()) { try { if ((bool)Acc.Call(kn, "CanCharge")) return true; } catch { } }
            return false;
        }
        public bool UseDrain = false;
        float _drainNext;
        /// <summary>
        /// Experiment (DPQ trace): the last dead portal of a side keeps ~130 enemies queued - nightly waves of that side refill it
        /// and it never crumbles (no final wave). Portals release their queue as defenders when our units come within
        /// defenseTriggerRange (8). Ride close in the morning with a full purse, then gallop back to the archers.
        /// </summary>
        bool DrainStep(float home, float hour, float px)
        {
            var k = Managers.kingdom;
            if (!UseDrain) return false;   // tested 2026-11-07: queue 65 -> 63 in a day, the king lost 20 coins per ride
            if (Time.time < _drainNext || !k.isDaytime || hour < 7f || hour > k.dayEnd - 9f || GameState.Coins < 20) return false;
            Portal target = null; int bestQ = 0;
            foreach (var po in AllPortals())
            {
                var dm = po.GetComponent<Damageable>();
                if (po.outerSpawner || dm == null || dm.hitPoints > 0) continue;
                int side = po.transform.position.x < home ? -1 : 1;
                bool liveSameSide = false;
                foreach (var p2 in AllPortals()) { var d2 = p2.GetComponent<Damageable>(); if (!p2.outerSpawner && (d2 == null || d2.hitPoints > 0) && (p2.transform.position.x - home) * side > 0) liveSameSide = true; }
                if (liveSameSide) continue;   // other dead portals drain on their own
                var q = Acc.Get<object>(po, "_spawnQueue") as System.Collections.ICollection;
                int qc = q != null ? q.Count : 0;
                if (qc > bestQ) { bestQ = qc; target = po; }
            }
            if (target == null || bestQ < 5) return false;
            var en = NearestEnemy(px);
            if (en != null && (en.GetComponent<Boss>() != null || en.GetComponent<Ogre>() != null)) return false;
            _drainNext = Time.time + 120f;   // at most every ~half day
            float tx = target.transform.position.x, s2 = tx < home ? -1f : 1f;
            Status = "Drain dead portal x" + tx.ToString("0") + " (queue " + bestQ + ")";
            Plugin.Log("DRAIN start: portal x" + tx.ToString("0") + " queue " + bestQ + " coins " + GameState.Coins);
            _safeMode = true;
            Push("goto " + F(tx - s2 * 6f) + " 1 " + F(20f + Mathf.Abs(tx - px) * 0.5f));
            Push("wait 1");
            Push("goto " + F(home) + " 2 " + F(20f + Mathf.Abs(tx - home) * 0.5f));
            return true;
        }
        float _dpqNext;
        /// <summary>Hourly: queue of every dead (uncrumbled) portal + live enemies, to see when the queue grows/shrinks.</summary>
        void DeadPortalTrace()
        {
            if (Time.time < _dpqNext) return;
            _dpqNext = Time.time + 10f;
            var sb = new System.Text.StringBuilder();
            foreach (var po in AllPortals())
            {
                var dm = po.GetComponent<Damageable>();
                if (po.outerSpawner || dm == null || dm.hitPoints > 0) continue;
                var q = Acc.Get<object>(po, "_spawnQueue") as System.Collections.ICollection;
                sb.Append(" x" + po.transform.position.x.ToString("0") + ":" + (q != null ? q.Count.ToString() : "?"));
            }
            if (sb.Length == 0) return;
            int en = 0, near = 0; float kx = 0;
            foreach (var e in UnityEngine.Object.FindObjectsOfType<Enemy>()) if (IsLiveEnemy(e)) en++;
            Plugin.Log("DPQ d" + GameState.Day + " h" + GameState.Hour.ToString("0") + (Managers.kingdom.isDaytime ? " day" : " night") + sb + " enemies=" + en);
        }
        float _chargeTrackUntil, _chargeTrackNext, _chargePaidAt = -1e6f;
        /// <summary>After a charge: log every knight once per game hour (x, fsm state, escort, coins) to see where charges fail.</summary>
        void TrackCharge()
        {
            if (Time.time > _chargeTrackUntil || Time.time < _chargeTrackNext) return;
            _chargeTrackNext = Time.time + 10f;
            var sb = new System.Text.StringBuilder("CHARGE TRACK d" + GameState.Day + " h" + GameState.Hour.ToString("0.0") + ":");
            // portal hit points: how close do the charges get? (charges cost ~3 knights + ~14 archers per portal)
            foreach (var po in AllPortals()) { if (po.outerSpawner) continue; var dm = po.GetComponent<Damageable>(); if (dm != null) sb.Append(" portal x" + po.transform.position.x.ToString("0") + " hp " + dm.hitPoints + ";"); }
            foreach (var kn in UnityEngine.Object.FindObjectsOfType<Knight>())
            {
                object cur = null; try { var fsm = Acc.Get<object>(kn, "_fsm"); cur = fsm.GetType().GetField("current").GetValue(fsm); } catch { }
                int ar = -1; try { var a = Acc.Get<object>(kn, "_archers"); ar = (int)a.GetType().GetProperty("Count").GetValue(a, null); } catch { }
                int kc = -1; try { kc = Acc.Wallet(kn).coins; } catch { }
                var tg = new System.Text.StringBuilder();
                foreach (var f in typeof(Knight).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance))
                {
                    string fn = f.Name.ToLower();
                    if (!(fn.Contains("wall") || fn.Contains("target") || fn.Contains("border") || fn.Contains("portal") || fn.Contains("dest") || fn.Contains("charge"))) continue;
                    object v = null; try { v = f.GetValue(kn); } catch { }
                    var comp = v as Component;
                    tg.Append(" " + f.Name + "=" + (comp != null ? comp.name.Replace("(Clone)", "") + "@" + comp.transform.position.x.ToString("0") : (v is float || v is int || v is bool || (v != null && v.GetType().IsEnum)) ? v.ToString() : (v == null ? "null" : v.GetType().Name)));
                }
                sb.Append(" [x" + kn.transform.position.x.ToString("0") + " " + cur + " esc=" + ar + " c=" + kc + tg + "]");
            }
            int en = 0; foreach (var e in UnityEngine.Object.FindObjectsOfType<Enemy>()) if (IsLiveEnemy(e)) en++;
            sb.Append(" enemies=" + en);
            Plugin.Log(sb.ToString());
        }
        float _crownLogAt;
        /// <summary>Numeric fields of a portal (spawn timing) and of the EnemyManager (limits) for the "queue never drains" question.</summary>
        static string PortalFields(Portal po)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var f in po.GetType().GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance))
                if ((f.FieldType == typeof(float) || f.FieldType == typeof(int)) && !f.Name.StartsWith("<")) { try { sb.Append(" " + f.Name + "=" + f.GetValue(po)); } catch { } }
            return sb.ToString();
        }
        static float _emLogDay = -1;
        static string EnemyMgrFields()
        {
            var em = Managers.enemies; if (em == null || _emLogDay == GameState.Day) return "";
            _emLogDay = GameState.Day;
            var sb = new System.Text.StringBuilder(" | EM:");
            foreach (var f in em.GetType().GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance))
                if (f.FieldType == typeof(float) || f.FieldType == typeof(int) || f.FieldType == typeof(bool)) { try { sb.Append(" " + f.Name + "=" + f.GetValue(em)); } catch { } }
            return sb.ToString();
        }
        int _finalPrepDay = -1;
        bool FeastWallStep(Payable[] payables, float home, float px, int coins)
        {
            int workers = UnityEngine.Object.FindObjectsOfType<Worker>().Length;
            int peasants = UnityEngine.Object.FindObjectsOfType<Peasant>().Length, onDisplay = 0; PayableShop hammer = null;
            foreach (var py in payables) { var sh = py as PayableShop; if (sh == null) continue; onDisplay += sh.GetItemCount(); if (sh.name.Contains("Hammer")) hammer = sh; }
            if (workers < 2 && peasants > onDisplay && hammer != null && SafeCanPay(hammer) && coins >= hammer.price) { Status = "Feast: buy hammer"; PayAt(hammer); return true; }
            if (workers < 1) return false;
            for (int side = -1; side <= 1; side += 2)
            {
                // nearest beggar camp on this side: the wall goes beyond it
                float camp = 0f;
                foreach (var b in UnityEngine.Object.FindObjectsOfType<Beggar>()) { float d = (b.transform.position.x - home) * side; if (d > 5f && (camp == 0f || d < camp)) camp = d; }
                if (camp == 0f) camp = 30f;
                // deer stay in their habitat (Deer._habitat) and only flee 2.5 units: enclose the nearest deer instead of herding
                float deerD = 0f;
                foreach (var dr in Resources.FindObjectsOfTypeAll<Deer>())
                {
                    if (dr == null || dr.hideFlags != HideFlags.None || !dr.transform.root.gameObject.activeSelf) continue;
                    float d = (dr.transform.position.x - home) * side;
                    if (d > 15f && d < 140f && (deerD == 0f || d < deerD)) deerD = d;
                }
                if (deerD > 0f) camp = Mathf.Max(camp - 3f, deerD + 2f);   // the wall goes just beyond that deer
                Payable best = null; float bestD = 0f; bool built = false;
                foreach (var p in payables)
                {
                    if (!(p is PayableUpgrade) || !p.name.StartsWith("Wall")) continue;
                    float d = (p.transform.position.x - home) * side;
                    if (d < camp + 3f || d > 150f) continue;
                    if (!p.name.StartsWith("Wall0")) { built = true; continue; }   // a built wall already stands out here
                    if ((p.isActiveAndEnabled && !SafeCanPay(p)) || OnCooldown(p.GetInstanceID()) || coins < p.price + 1 || TooLateFor(p.transform.position.x, home)) continue;   // far spots are deactivated (culling) until the king gets there
                    if (d > bestD) { bestD = d; best = p; }
                }
                if (built) { FeastWhy("wall side " + side + ": a built wall already stands beyond the camp"); continue; }
                if (best == null)
                {
                    // no buildable spot: clear the trees around the nearest wall spot beyond the camp (wall spots in the forest
                    // only become payable once the land around them is cleared - forum: "walls in the forest clearings")
                    Payable spot = null; float sd = 1e6f;
                    foreach (var p in payables)
                    {
                        if (!(p is PayableUpgrade) || !p.name.StartsWith("Wall0")) continue;
                        float d = (p.transform.position.x - home) * side;
                        if (d < camp + 3f || d > 150f || TooLateFor(p.transform.position.x, home)) continue;
                        if (d < sd) { sd = d; spot = p; }
                    }
                    if (spot != null)
                    {
                        Payable tree = null; float td = 1e6f;
                        foreach (var p in payables)
                        {
                            if (!p.name.StartsWith("Tree") || OnCooldown(p.GetInstanceID()) || coins < p.price + 1) continue;
                            float d = Mathf.Abs(p.transform.position.x - spot.transform.position.x);
                            if (d < 8f && d < td && (!p.isActiveAndEnabled || SafeCanPay(p))) { td = d; tree = p; }
                        }
                        if (tree != null)
                        {
                            Cool(tree.GetInstanceID(), 120f);
                            Status = "Feast: clear forest for a wall at x" + spot.transform.position.x.ToString("0") + " (tree x" + tree.transform.position.x.ToString("0") + ")";
                            PayAt(tree); return true;
                        }
                    }
                    var sb = new System.Text.StringBuilder();
                    foreach (var p in payables) if (p is PayableUpgrade && p.name.StartsWith("Wall")) { float d = (p.transform.position.x - home) * side; if (d > 0f) sb.Append(" " + p.name + "@" + p.transform.position.x.ToString("0") + "(" + p.price + (SafeCanPay(p) ? "" : "!") + ")"); }
                    FeastWhy("wall side " + side + ": no spot (camp " + camp.ToString("0") + ", coins " + coins + ", workers " + workers + "):" + sb);
                    continue;
                }
                Cool(best.GetInstanceID(), 90f);
                Status = "Feast: forest wall " + (side < 0 ? "left" : "right") + " x" + best.transform.position.x.ToString("0");
                PayAt(best); return true;
            }
            return false;
        }
        int _knightDiagDay = -1, _knightMoveWarned;
        /// <summary>Ground coins incl. deactivated far ones (FindObjectsOfType misses them - guide: "run right collecting all the coins").</summary>
        static Coin FarCoin(float px, float minX, float maxX, float home)
        {
            Coin best = null; float bd = 1e6f;
            foreach (var c in Resources.FindObjectsOfTypeAll<Coin>())
            {
                if (c == null || c.pickedUp || c.hideFlags != HideFlags.None || c.transform.parent == null || !c.transform.root.gameObject.activeSelf) continue;
                float x = c.transform.position.x;
                if (x < minX || x > maxX || TooLateFor(x, home)) continue;
                float d = Mathf.Abs(x - px);
                if (d < bd) { bd = d; best = c; }
            }
            return best;
        }
        static int CountCoins(float home, float range)
        {
            int n = 0;
            foreach (var c in Resources.FindObjectsOfTypeAll<Coin>())
                if (c != null && !c.pickedUp && c.hideFlags == HideFlags.None && c.transform.parent != null && c.transform.root.gameObject.activeSelf && Mathf.Abs(c.transform.position.x - home) < range) n++;
            return n;
        }
        /// <summary>A trip to x and back home cannot be finished before dusk (day-2 game over 78 out at night).</summary>
        static bool TooLateFor(float x, float home)
        {
            var k = Managers.kingdom; if (k == null) return false;
            float hoursNeeded = 2f * Mathf.Abs(x - home) / 30f + 2f;   // there and back at ~30 units per game hour, plus a margin
            return !k.isDaytime || GameState.Hour + hoursNeeded > k.dayEnd - 1f;
        }
        /// <summary>army1: the day counter stays 0 until dawn, so camps up to 75 out are fine at night (7 archers + 7 unspent coins waited all night).</summary>
        bool TooLateForBeggar(float x)
        {
            var k = Managers.kingdom; var am = Managers.achievements;
            if (Mode == "army1" && am != null && am.counters != null && am.counters[1] == 0 && Mathf.Abs(x - k.campfirePosition) < 75f) return false;
            return TooLateFor(x, k.campfirePosition);
        }
        public bool FirstDayFocus = false;
        static bool _chestTypeLogged;
        int _rerolls; bool _mapChecked;
        public float Army1Range = 130f;
        public bool BootDays = true;
        public float Army1Chest2 = 0f;   // 110 tested: the far trip used the whole day (1 archer, 11 coins left) - 0 = off   // max distance of the 2nd chest (map reroll otherwise)
        public float Army1Check = 90f;    // day 0 is short: 24 coins (8 recruits + 8 bows) must lie within ~80 of the camp, otherwise reroll   // guide: run to the camps on both sides (four camps incl. the town centre) and loot chests on the way
        // coin ledger for First Day Army: every purse change with the action that was running
        public bool Army1Herd = true;
        public bool Army1NightChest = true;
        public bool Army1Merchant = true;   // tested: refills a RANDOM shop - the hammer shop turned all recruits into builders (0 archers)
        float _hbNext, _begDiagAt; int _lastDC = -1;
        public float SlowUntil;   // unscaled time: Plugin caps the game speed until then
        bool _merLogged, _merDone; float _merPaidAt = -1f; int _merHammers0; Chest _traceChest; float _traceUntil, _traceNext;
        int _ledgerLast = -1, _ledgerDay = -1; System.Collections.Generic.Dictionary<string, int> _ledgerIn = new System.Collections.Generic.Dictionary<string, int>(), _ledgerOut = new System.Collections.Generic.Dictionary<string, int>();
        public void CoinLedger()
        {
            int c = GameState.Coins, d = GameState.Day;
            if (_traceChest != null && Time.time < _traceUntil && Time.time >= _traceNext)
            {
                _traceNext = Time.time + 1f; float tx = _traceChest.transform.position.x; var sb2 = new System.Text.StringBuilder();
                int n = 0; foreach (var cn in UnityEngine.Object.FindObjectsOfType<Coin>()) { float dx = cn.transform.position.x - tx; if (Mathf.Abs(dx) > 25f) continue; n++; if (n <= 12) sb2.Append(" " + dx.ToString("0.0") + "/" + cn.transform.position.y.ToString("0.0") + (cn.pickedUp ? "P" : "") + (cn.droppedByPlayer ? "D" : "") + (OnCooldown(cn.GetInstanceID()) ? "C" : "")); }
                Plugin.Log("CHEST TRACE t+" + (Time.time - _traceUntil + 15f).ToString("0") + " chestCoins=" + _traceChest.coins + " purse=" + c + " px-chest=" + (GameState.PX - tx).ToString("0.0") + " status=" + Status + " coins near(" + n + "):" + sb2);
            }
            var amL = Managers.achievements;
            if (amL != null && amL.counters != null) { int dc = amL.counters[1]; if (_lastDC == 0 && dc == 1) Plugin.Log("FDA DAWN archers=" + UnityEngine.Object.FindObjectsOfType<Archer>().Length + " made=" + amL.counters[3] + " coins=" + c + " h" + GameState.Hour.ToString("0.0")); _lastDC = dc; }
            if (Mode == "master" && GameState.Hour >= 4f && GameState.Hour <= 12f && Time.time >= _mornHbAt) { _mornHbAt = Time.time + 10f; var kq = Managers.kingdom; var enq = NearestEnemy(GameState.PX); Plugin.Log("MORNING d" + d + " h" + GameState.Hour.ToString("0.0") + " x" + GameState.PX.ToString("0") + " c" + c + " isDay=" + kq.isDaytime + " knightReady=" + KnightReady() + " nearestEnemy=" + (enq != null ? (enq.transform.position.x - GameState.PX).ToString("0") : "-") + " cmd=" + _pl.Queue.Describe() + " | " + Status); }
            if (d == 0 && Time.time >= _hbNext) { _hbNext = Time.time + 15f; Plugin.Log("A1 HB h" + GameState.Hour.ToString("0.0") + " x" + GameState.PX.ToString("0") + " c" + c + " | " + Status); }
            if (_ledgerDay != d)
            {
                if (_ledgerDay >= 0 && (_ledgerIn.Count > 0 || _ledgerOut.Count > 0))
                {
                    var sb = new System.Text.StringBuilder("COIN LEDGER day " + _ledgerDay + " " + Mode + " (tutorialDone=" + (Managers.tutorial != null && Managers.tutorial.isCompleted) + " merchantSeen=" + _merLogged + ") | in:");
                    foreach (var kv in _ledgerIn) sb.Append(" " + kv.Key + "=" + kv.Value);
                    sb.Append(" | out:"); foreach (var kv in _ledgerOut) sb.Append(" " + kv.Key + "=" + kv.Value);
                    Plugin.Log(sb.ToString());
                }
                try { var pl = GameState.Player; var sd = pl != null ? Acc.Get<Steed>(pl, "_steed") : null; if (sd != null) Plugin.Log("STEED eatDelay=" + Acc.Get<float>(sd, "eatDelay") + " eatDuration=" + Acc.Get<float>(sd, "eatDuration") + " wellFed=" + Acc.Get<float>(sd, "wellFedDuration") + " runRate=" + Acc.Get<float>(sd, "runStaminaRate") + " standRate=" + Acc.Get<float>(sd, "standStaminaRate") + " fedTimer=" + Acc.Get<float>(pl, "_wellFedTimer") + " ground=" + Acc.GetInt(pl, "_groundType")); } catch (System.Exception e) { Plugin.Log("STEED log: " + e.Message); }
                { var st = new System.Text.StringBuilder("STATUES:"); foreach (var su in AllInScene<Statue>()) st.Append(" " + su.name.Replace("(Clone)", "") + " x" + su.transform.position.x.ToString("0") + " $" + su.price); Plugin.Log(st.ToString()); }
                try { float hm0 = Managers.kingdom.campfirePosition; var fs = new System.Text.StringBuilder("FARM day " + d + ": farmers " + UnityEngine.Object.FindObjectsOfType<Farmer>().Length + " walls " + WallEdge(-1, hm0).ToString("0") + "/" + WallEdge(1, hm0).ToString("0") + " exposed " + FarmsExposed(hm0) + " outerL L" + (OuterWall(-1, hm0) != null ? OuterWall(-1, hm0).level.ToString() : "-") + " outerR L" + (OuterWall(1, hm0) != null ? OuterWall(1, hm0).level.ToString() : "-") + " |"); foreach (var fh in UnityEngine.Object.FindObjectsOfType<Farmhouse>()) if (Mathf.Abs(fh.transform.position.x - hm0) < 80f) fs.Append(" x" + fh.transform.position.x.ToString("0") + " L" + fh.level); Plugin.Log(fs.ToString());
                    var fl = new System.Text.StringBuilder("FARMLAND day " + d + ":"); int linked = 0;
                    foreach (var f in UnityEngine.Object.FindObjectsOfType<Farmland>()) { if (Mathf.Abs(f.transform.position.x - hm0) > 80f) continue; bool lk = false; object fp = "?"; try { lk = (bool)Acc.Call(f, "get_linked"); fp = Acc.Call(f, "get_currentFarmPoints"); } catch { } if (lk) linked++; fl.Append(" x" + f.transform.position.x.ToString("0") + (lk ? "L" : "") + "/" + fp); }
                    fl.Append(" | linked " + linked + " | payables near farms:");
                    foreach (var fh in UnityEngine.Object.FindObjectsOfType<Farmhouse>()) if (Mathf.Abs(fh.transform.position.x - hm0) < 80f) foreach (var py in UnityEngine.Object.FindObjectsOfType<Payable>()) if (Mathf.Abs(py.transform.position.x - fh.transform.position.x) < 15f) fl.Append(" " + py.name.Replace("(Clone)", "") + "@" + py.transform.position.x.ToString("0") + "$" + py.price);
                    Plugin.Log(fl.ToString()); } catch (System.Exception e) { Plugin.Log("FARM log: " + e.Message); }
                try
                {
                    // the wave schedule: cycles of N regular days -> 1 boss day -> 1 recovery day (Director.AddCycle)
                    var dir = Managers.director; var evs = Acc.Get<object>(dir, "_events") as System.Collections.IList;
                    var ws = new System.Text.StringBuilder("WAVES ahead (day " + d + ", regular days per cycle " + Acc.Get<object>(dir, "numRegularDays") + "):");
                    var seen = new System.Collections.Generic.HashSet<string>();
                    if (evs != null) foreach (var ev in evs)
                    {
                        if (ev == null) continue; object wv = null; try { wv = ev.GetType().GetProperty("wave", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic).GetValue(ev, null); } catch { }
                        if (wv == null || (wv as UnityEngine.Object) == null) continue;
                        int sd = -1; try { sd = (int)ev.GetType().GetField("startDay", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic).GetValue(ev); } catch { }
                        object sdSide = null; try { sdSide = ev.GetType().GetField("side", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic).GetValue(ev); } catch { }
                        string wkey = sd + ":" + ((UnityEngine.Object)wv).name; if (!seen.Add(wkey + sdSide)) continue;
                        ws.Append(" d" + sd + " " + ((UnityEngine.Object)wv).name + "(" + sdSide + ")");
                    }
                    Plugin.Log(ws.ToString());
                } catch (System.Exception e) { Plugin.Log("WAVES log: " + e.Message); }
                { var cs = new System.Text.StringBuilder("CHESTS day " + d + ":"); foreach (var ch in AllChests()) cs.Append(" x" + ch.transform.position.x.ToString("0") + "=" + ch.coins + (ch.gameObject.activeInHierarchy ? "" : "(inactive)")); Plugin.Log(cs.ToString()); }
                _ledgerIn.Clear(); _ledgerOut.Clear(); _ledgerDay = d; _ledgerLast = c; return;
            }
            if (_ledgerLast < 0) { _ledgerLast = c; return; }
            int delta = c - _ledgerLast; _ledgerLast = c;
            if (delta == 0) return;
            string key = System.Text.RegularExpressions.Regex.Replace(Status ?? "?", @"[0-9]+|\(.*\)", "").Trim();
            var dict = delta > 0 ? _ledgerIn : _ledgerOut; int v; dict.TryGetValue(key, out v); dict[key] = v + Mathf.Abs(delta);
        }
        void ThinkArmy1(bool feast, bool boot = false)
        {
            var k = Managers.kingdom; var am = Managers.achievements;
            float px = GameState.PX, home = k.campfirePosition;
            int coins = GameState.Coins;
            _safeMode = true;
            // 1. map check: enough coins on the ground and in chests near the start? otherwise reroll the map
            if (!_mapChecked && !feast && !boot)
            {
                int avail = coins;
                foreach (var c in UnityEngine.Object.FindObjectsOfType<Coin>()) if (!c.pickedUp && Mathf.Abs(c.transform.position.x - home) < Army1Check) avail++;
                foreach (var ch in AllChests()) if (!ch.isEmpty && Mathf.Abs(ch.transform.position.x - home) < Army1Check) avail += ch.coins;
                if (!_chestTypeLogged) { _chestTypeLogged = true; var ct = typeof(Chest); var sb = new System.Text.StringBuilder("CHEST TYPE base=" + ct.BaseType + " methods:"); foreach (var m in ct.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly)) sb.Append(" " + m.Name); sb.Append(" fields:"); foreach (var f in ct.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly)) sb.Append(" " + f.Name); Plugin.Log(sb.ToString()); }
                {
                    var census = new System.Collections.Generic.Dictionary<string, int>(); var samples = new System.Collections.Generic.Dictionary<string, string>();
                    foreach (var c in Resources.FindObjectsOfTypeAll<Coin>())
                    {
                        if (c == null || c.hideFlags != HideFlags.None) continue;
                        string key = c.name + " | parent=" + (c.transform.parent != null ? c.transform.parent.name : "-") + " | active=" + c.gameObject.activeSelf + " | picked=" + c.pickedUp;
                        int cnt; census.TryGetValue(key, out cnt); census[key] = cnt + 1;
                        if (!samples.ContainsKey(key)) samples[key] = c.transform.position.x.ToString("0");
                    }
                    foreach (var kv in census) Plugin.Log("COIN CENSUS " + kv.Value + "x " + kv.Key + " (e.g. x" + samples[kv.Key] + ")");
                }
                foreach (var ch in AllChests())
                    Plugin.Log("CHEST " + ch.name + " x" + ch.transform.position.x.ToString("0") + " spill=" + ch.spillRange + " coins=" + ch.coins + " empty=" + ch.isEmpty + " active=" + ch.gameObject.activeInHierarchy + " parent=" + (ch.transform.parent != null ? ch.transform.parent.name : "-") + " root=" + ch.transform.root.name);
                _mapChecked = true;
                Plugin.Log("army1: coins reachable on this map = " + avail + " (reroll " + _rerolls + ")");
                // feast (forum): needs a forest clearing (free wall spot 50-120 out) for a far wall, so the archers hunt the forest
                int clearings = 0;
                if (!FirstDayFocus) foreach (var py in UnityEngine.Object.FindObjectsOfType<Payable>()) { float d = Mathf.Abs(py.transform.position.x - home); if (py is PayableUpgrade && py.name.StartsWith("Wall0") && d >= 50f && d <= 120f) clearings++; }
                Plugin.Log("army1: forest clearings 50-120 out = " + clearings);
                if (!FirstDayFocus && clearings == 0 && _rerolls < 300 && NormalizeRunType(ConfigMode) == "auto") avail = 0;   // force a reroll
                if (!FirstDayFocus && clearings > 0) avail = Mathf.Max(avail, 18);   // feast: the chest rule is only for First Day Army
                if (Campaign.Missing(Campaign.FirstDay) && !Campaign.Missing(Campaign.FourthDay))
                {
                    // First Day Army: short camp trips and huntable deer near the camp (deer drop 2 coins each)
                    int nearCamps = 0, nearDeer = 0;
                    var campXs = new System.Collections.Generic.List<float>();
                    foreach (var bg in UnityEngine.Object.FindObjectsOfType<Beggar>()) { float bx = bg.transform.position.x; if (Mathf.Abs(bx - home) < 60f && !campXs.Exists(c => Mathf.Abs(c - bx) < 10f)) campXs.Add(bx); }
                    nearCamps = campXs.Count;
                    foreach (var dr in Resources.FindObjectsOfTypeAll<Deer>()) if (dr != null && dr.hideFlags == HideFlags.None && dr.transform.root.gameObject.activeSelf && Mathf.Abs(dr.transform.position.x - home) < 50f) nearDeer++;
                    Plugin.Log("army1: camps within 60 = " + nearCamps + ", deer within 50 = " + nearDeer);
                    if (false && (nearCamps < 2 || nearDeer < 3) && _rerolls < 300 && NormalizeRunType(ConfigMode) == "auto") avail = 0;
                    // ledger (8 runs): day-0 income 15-24 with one chest, 8 archers need ~25 -> both chests are needed.
                    // Each map has one chest per side; the far one lies 130-215 out: reroll until it is within Army1Chest2.
                    var cd = new System.Collections.Generic.List<float>();
                    foreach (var ch in AllChests()) if (!ch.isEmpty) cd.Add(Mathf.Abs(ch.transform.position.x - home));
                    cd.Sort(); float second = cd.Count >= 2 ? cd[1] : 1e6f;
                    Plugin.Log("army1: chest distances " + string.Join(",", cd.ConvertAll(v => v.ToString("0")).ToArray()) + " (need 2nd <= " + Army1Chest2 + ")");
                    if (Army1Chest2 > 0f && second > Army1Chest2 && _rerolls < 300 && NormalizeRunType(ConfigMode) == "auto") avail = 0;
                }
                if (avail < 18 && _rerolls < 300   /* maps have one chest per side at 100-215: 18 = ground coins + a near chest; archers add hunting coins (guide) */ && NormalizeRunType(ConfigMode) == "auto")
                {
                    _rerolls++; _lastDaySeen = -1; _pl.Queue.Clear();
                    Acc.Call(Managers.game, "Restart");
                    Status = "army1: reroll map"; Push("wait 2"); return;
                }
                Plugin.Log("army1: map accepted after " + _rerolls + " rerolls"); _rerolls = 0;   // the 300 cap is per attempt (it was a lifetime cap: maps without a chest were played)
            }
            var payables = UnityEngine.Object.FindObjectsOfType<Payable>();
            // 2. danger
            var e = NearestEnemy(px);
            if (e != null && Mathf.Abs(e.transform.position.x - px) < 10f && !WallBetween(px, e.transform.position.x))
            { Status = "army1: dodge"; Push("goto " + F(px + (px > e.transform.position.x ? 14f : -14f)) + " 1 2"); return; }
            // night: stay by the fire (feast runs over several days)
            if ((feast || boot) && (!k.isDaytime || GameState.Hour >= k.dayEnd - 1.5f))
            { Status = "Feast: night at the fire"; if (Mathf.Abs(px - home) > 2f) Push("goto " + F(home) + " 1 6"); else Push("wait 1"); return; }
            // feast (forum guide): walls out in the forest clearings beyond a beggar camp - archers then roam and hunt the
            // whole forest (deer respawn near camps). Two builders, then the outermost free wall spot per side within 100.
            if (feast && GameState.Day >= 1 && k.isDaytime && GameState.Hour < k.dayEnd - 5f && FeastWallStep(payables, home, px, coins)) return;
            // feast: herding has priority once a small army exists (guide: herd deer towards the archers)
            if (feast && am != null && am.counters[3] >= 4 && am.counters[1] >= 2 && FeastStep()) return;   // forum: build up on days 1-3 (walls, recruits), herd hard on day 4
            // 3. coins & chests close by (far ones only when coins are needed - see below)
            foreach (var ch in AllChests())
            {
                float cx = ch.transform.position.x;
                if (!ch.isEmpty && ch.gameObject.activeInHierarchy && !OnCooldown(ch.GetInstanceID()) && Mathf.Abs(cx - px) < 25f) { Cool(ch.GetInstanceID(), 60f);   /* the camp chest refills during the day */ Status = "army1: chest near (" + ch.coins + ")"; if (!feast && ch.coins > 0) { _traceChest = ch; _traceUntil = Time.time + 15f; _traceNext = 0f; } float thr = cx + (cx >= px ? 3f : -3f); Push("goto " + F(cx - (cx >= px ? 5f : -5f)) + " 1 15"); Push("slow 25"); Push("walkto " + F(thr) + " 0.3 20"); Push("wait 2"); return; }
            }
            var coin = NearestCoin(px, px - 25f, px + 25f);
            if (coin != null && !(coin.droppedByPlayer && Time.time - _lastTap < 15f)) { Cool(coin.GetInstanceID(), 20f); Status = "army1: coin"; Push("goto " + F(coin.transform.position.x) + " 0.3 15"); return; }
            // 4. fire (opens the bow shop)
            var fire = Find(payables, x => x is PayableUpgrade && x.name.StartsWith("Castle0") && SafeCanPay(x));
            if (fire != null && coins >= fire.price) { Status = "army1: light fire"; PayAt(fire); return; }
            // far chest FIRST (right after the fire): day 0 is only ~15 h of daylight at ~25 units/h, a chest 100+ out
            // is only reachable in the morning; camps on the way are recruited on the return trip.
            if (!feast && !boot && Army1Chest2 > 0f && fire == null && Find(payables, x => x.name.StartsWith("Castle0")) == null && GameState.Day == 0)
            {
                foreach (var ch in AllChests())
                {
                    float cx = ch.transform.position.x, dh = Mathf.Abs(cx - home);
                    if (ch.isEmpty || dh <= 90f || dh > Army1Chest2 + 5f || OnCooldown(ch.GetInstanceID()) || TooLateFor(cx, home)) continue;
                    Cool(ch.GetInstanceID(), 1e7f); float sgn = cx >= px ? 1f : -1f;
                    Status = "army1: far chest first (" + ch.coins + ", " + dh.ToString("0") + " out)"; Plugin.Log(Status + " h" + GameState.Hour.ToString("0.0"));
                    _traceChest = ch; _traceUntil = Time.time + 40f; _traceNext = 0f;
                    Push("goto " + F(cx - sgn * 5f) + " 1 " + F(10f + Mathf.Abs(cx - px) * 0.6f)); Push("slow 40"); Push("walkto " + F(cx + sgn * 3f) + " 0.3 20"); Push("wait 2");
                    Push("walkto " + F(cx - 10f) + " 0.3 14"); Push("walkto " + F(cx + 10f) + " 0.3 24"); Push("walkto " + F(cx) + " 0.3 14");
                    return;
                }
            }
            // merchant (game code): one payment -> a random shop (bows or hammers) is refilled to maxItems for FREE.
            // Forum: "on day one a merchant may appear and offer bows". Only spawns after the tutorial counts as completed.
            if (!feast && !boot)
            {
                var mer = UnityEngine.Object.FindObjectOfType<Merchant>();
                if (mer != null && !_merLogged)
                {
                    _merLogged = true; var shopsL = new System.Text.StringBuilder();
                    foreach (var sh in k.shops) if (sh != null) shopsL.Append(" " + sh.name + "(" + sh.GetItemCount() + "/" + sh.maxItems + " $" + sh.price + ")");
                    Plugin.Log("MERCHANT seen d" + GameState.Day + " h" + GameState.Hour.ToString("0.0") + " x" + mer.transform.position.x.ToString("0") + " price=" + mer.price + " canPay=" + mer.CanPay() + " shops:" + shopsL);
                }
                if (Army1Merchant && mer != null && mer.CanPay() && coins >= mer.price && Mathf.Abs(mer.transform.position.x - home) < 70f && !TooLateFor(mer.transform.position.x, home))
                {
                    int bowFree = 0; foreach (var sh in k.shops) if (sh != null && sh.name.Contains("Bow")) bowFree = sh.maxItems - sh.GetItemCount();
                    if (bowFree * 2 > mer.price + 1)
                    {
                        if (_merPaidAt < 0f)
                        {
                            _merPaidAt = Time.time; _merHammers0 = 0; var shl = new System.Text.StringBuilder();
                            foreach (var sh in k.shops) if (sh != null) { shl.Append(" " + sh.name + "(" + sh.GetItemCount() + "/" + sh.maxItems + ")"); if (sh.name.Contains("Hammer")) _merHammers0 = sh.GetItemCount(); }
                            Plugin.Log("MERCHANT pay h" + GameState.Hour.ToString("0.0") + " shops:" + shl);
                        }
                        Status = "army1: pay the merchant (" + mer.price + ", bow slots free " + bowFree + ")"; PayAt(mer); return;
                    }
                }
                // after paying: he walks to a RANDOM shop. Hammers = recruits turn into builders -> this map is lost, reroll it.
                if (_merPaidAt >= 0f && !_merDone)
                {
                    int hm = 0, bw = 0; foreach (var sh in k.shops) if (sh != null) { if (sh.name.Contains("Hammer")) hm = sh.GetItemCount(); if (sh.name.Contains("Bow")) bw = sh.GetItemCount(); }
                    int wk = UnityEngine.Object.FindObjectsOfType<Worker>().Length;
                    if (hm > _merHammers0 + 1 || wk > 0) { _merDone = true; Plugin.Log("MERCHANT result: HAMMERS (" + hm + ", workers " + wk + ") -> reroll map"); if (_rerolls < 300 && NormalizeRunType(ConfigMode) == "auto") { _rerolls++; _lastDaySeen = -1; _pl.Queue.Clear(); Acc.Call(Managers.game, "Restart"); Status = "army1: reroll map (merchant hammers)"; Push("wait 2"); return; } }
                    else if (bw >= 3) { _merDone = true; Plugin.Log("MERCHANT result: BOWS (" + bw + ") h" + GameState.Hour.ToString("0.0")); }
                    else if (Time.time - _merPaidAt > 120f) { _merDone = true; Plugin.Log("MERCHANT result: nothing seen after 120 s (hammers " + hm + ", bows " + bw + ")"); }
                }
            }
            // 5. bows for every idle peasant, otherwise recruit until 8 archers are possible
            int peasants = UnityEngine.Object.FindObjectsOfType<Peasant>().Length;
            int archersMade = am != null ? am.counters[3] : 0;
            PayableShop bow = null; int onDisplay = 0;
            foreach (var py in payables) { var sh = py as PayableShop; if (sh == null) continue; onDisplay += sh.GetItemCount(); if (sh.name.Contains("Bow")) bow = sh; }
            if (boot && GameState.Day >= 1 && peasants > onDisplay && UnityEngine.Object.FindObjectsOfType<Worker>().Length < 2)
            {
                PayableShop hm = null; foreach (var py in payables) { var sh = py as PayableShop; if (sh != null && sh.name.Contains("Hammer")) hm = sh; }
                if (hm != null && SafeCanPay(hm) && coins >= hm.price) { Status = "boot: buy hammer"; PayAt(hm); return; }
            }
            int target = boot ? 12 : feast ? 15 : 8;
            // guide route (First Day Army): recruit at every camp first, buy all bows when back at the camp. Buy a bow
            // right away only when standing near the shop or when nobody is left to recruit (no back-and-forth trips).
            bool routeMode = !boot && !feast;
            Beggar nextBeggar = null;
            if (routeMode && archersMade + peasants < target && coins >= 1)
            {
                nextBeggar = NearestBeggar(px, home - Army1Range, home + Army1Range);
                if (nextBeggar != null && TooLateFor(nextBeggar.transform.position.x, home)) nextBeggar = null;
            }
            bool nearShop = bow != null && Mathf.Abs(PayX(bow) - px) < 20f;
            if (feast && GameState.Day >= 1 && UnityEngine.Object.FindObjectsOfType<Worker>().Length < 2)
            {
                // pre-stock a hammer: peasants grab the bows that are already on display, so a free peasant never shows up
                PayableShop hm2 = null; foreach (var py in payables) { var sh = py as PayableShop; if (sh != null && sh.name.Contains("Hammer")) hm2 = sh; }
                if (hm2 != null && hm2.GetItemCount() == 0 && SafeCanPay(hm2) && coins >= hm2.price) { Status = "Feast: buy hammer (forest walls)"; PayAt(hm2); return; }
            }
            if (peasants > onDisplay && bow != null && SafeCanPay(bow) && coins >= bow.price && (!routeMode || nextBeggar == null || GameState.Hour >= k.dayEnd - 3f || !k.isDaytime || (nearShop && coins >= bow.price + 2))) {   /* day counter 0 lasts until dawn: recruit by day, arm them in the evening/night with the archers' coins */ Status = "army1: buy bow (" + archersMade + "/8)"; PayAt(bow); return; }
            // night (day counter still 0): a bow already on display lets the next recruit arm himself at once (the last peasant missed dawn by minutes)
            if (!feast && !boot && bow != null && am != null && am.counters[1] == 0 && !k.isDaytime && archersMade + onDisplay < target && onDisplay < 2 && coins >= bow.price + 1 && SafeCanPay(bow))
            { Status = "army1: pre-buy bow (" + archersMade + "/8)"; PayAt(bow); return; }
            if (archersMade + peasants < target && coins >= 1)   /* guide: recruit all four camps first (1 coin each), buy bows later from archer income */   /* a bow on display needs a peasant to carry it - it is not an archer yet (7 + 1 bow waited all evening) */
            {
                var b = NearestBeggar(px, home - Army1Range, home + Army1Range);
                if (b != null && !TooLateForBeggar(b.transform.position.x)) { Cool(b.GetInstanceID(), 8f); _lastTap = Time.time; Status = "army1: recruit (" + archersMade + "/8)"; Recruit(b); return; }   // whole camp per trip (up to 3)
            }
            if (feast && FeastStep()) return;   // guide: herd deer towards the archers, 10th deer exactly on day 4
            // far chests and coins (the bot starts with 0 coins: 8 archers need ~24)
            Chest far = null; float fd = 1e6f;
            foreach (var ch in AllChests())
            {
                float cx = ch.transform.position.x;
                if (ch.isEmpty || OnCooldown(ch.GetInstanceID()) || Mathf.Abs(cx - home) > (feast ? Army1Range : Mathf.Max(90f, Army1Chest2 + 5f))) continue;   /* guide: a chest only if it lies between the camps */
                if (Mathf.Abs(cx - px) < fd) { fd = Mathf.Abs(cx - px); far = ch; }
            }
            if (far != null && !TooLateFor(far.transform.position.x, home)) { Cool(far.GetInstanceID(), 1e7f);   /* one visit per chest: inactive/template chests gave nothing and were revisited all day */ float cx = far.transform.position.x; Status = "army1: chest (" + far.coins + ")"; if (!feast) { _traceChest = far; _traceUntil = Time.time + 40f; _traceNext = 0f; } float sgn = cx >= px ? 1f : -1f; Push("goto " + F(cx - sgn * 5f) + " 1 " + F(10f + Mathf.Abs(cx - px) * 0.6f)); Push("slow 40"); Push("walkto " + F(cx + sgn * 3f) + " 0.3 20"); Push("wait 2"); return; }   /* the +-10 sweep took ~3 h at walking speed; the coins land within +-1.5 and are picked by the coin step */   /* OnTriggerEnter2D spills the coins within spillRange: sweep the whole range */
            var coinFar = NearestCoin(px, home - 60f, home + 60f);   /* FarCoin found phantom coins (4 h trips for nothing) */
            if (coinFar != null && !TooLateFor(coinFar.transform.position.x, home) && !(coinFar.droppedByPlayer && Time.time - _lastTap < 15f)) { Cool(coinFar.GetInstanceID(), 30f); Status = "army1: coin far"; Push("goto " + F(coinFar.transform.position.x) + " 0.3 " + F(10f + Mathf.Abs(coinFar.transform.position.x - px) * 0.6f)); return; }
            // idle afternoon (h11-h19 was spent waiting with 0-1 coins): drive deer into the archers - 2 coins per deer
            if (!feast && !boot && Army1Herd && FeastStep(true)) { Status = "army1: " + Status; return; }
            // guide: "collect coins from your archers" - hunting archers hand their coins to the king only when he passes by
            bool night0 = am != null && am.counters != null && am.counters[1] == 0 && !k.isDaytime;   // archers carry their hunting coins at night too - they arrived only at h4.3 in a 7-archer run
            if (!feast && (k.isDaytime || night0) && !OnCooldown(777100))
            {
                Archer pick = null; float pd = 0f;
                foreach (var ar in UnityEngine.Object.FindObjectsOfType<Archer>())
                {
                    float ax = ar.transform.position.x, d = Mathf.Abs(ax - px);
                    if (d < 6f || Mathf.Abs(ax - home) > 70f || OnCooldown(ar.GetInstanceID()) || (!night0 && TooLateFor(ax, home))) continue;
                    if (d > pd) { pd = d; pick = ar; }
                }
                if (pick != null)
                {
                    Cool(pick.GetInstanceID(), 30f); Cool(777100, 3f);
                    Status = "army1: collect archer coins";
                    Push("goto " + F(pick.transform.position.x) + " 1 " + F(8f + pd * 0.5f)); Push("wait 1");
                    return;
                }
            }
            // night far chest: the day counter stays 0 until ~h5, the night (~10 h) is free travel time. Peasants waiting for
            // bows at night (3 peasants, 0 coins in one run) need exactly the 8 coins of the far chest.
            if (!feast && !boot && Army1NightChest && am != null && am.counters[1] == 0 && !k.isDaytime && archersMade < 8 && coins < 2 * Mathf.Max(1, 8 - archersMade))
            {
                float h = GameState.Hour, left = h >= 12f ? 29f - h : 5f - h;
                Chest nc = null; float nd = 1e6f;
                foreach (var ch in AllChests())
                {
                    float cx = ch.transform.position.x, dh = Mathf.Abs(cx - home);
                    if (ch.isEmpty || OnCooldown(ch.GetInstanceID()) || 2f * dh / 25f + 1.5f > left) continue;
                    if (dh < nd) { nd = dh; nc = ch; }
                }
                if (nc != null)
                {
                    float cx = nc.transform.position.x, sgn = cx >= px ? 1f : -1f; Cool(nc.GetInstanceID(), 1e7f);
                    Status = "army1: night chest (" + nd.ToString("0") + " out, " + left.ToString("0.0") + " h left)"; Plugin.Log(Status);
                    _traceChest = nc; _traceUntil = Time.time + 40f; _traceNext = 0f;
                    Push("goto " + F(cx - sgn * 5f) + " 1 " + F(10f + Mathf.Abs(cx - px) * 0.6f)); Push("slow 40"); Push("walkto " + F(cx + sgn * 3f) + " 0.3 20"); Push("wait 2");
                    return;
                }
            }
            if (!feast && coins >= 1 && Time.time >= _begDiagAt)
            {
                _begDiagAt = Time.time + 10f; var sb = new System.Text.StringBuilder("BEGGAR DIAG h" + GameState.Hour.ToString("0.0") + " d" + GameState.Day + " c" + coins + " peasants " + peasants + " archers " + archersMade + " target " + target + ":");
                foreach (var bg in UnityEngine.Object.FindObjectsOfType<Beggar>())
                {
                    float bx = bg.transform.position.x; bool np = false; foreach (var po in AllPortals()) if (Mathf.Abs(po.transform.position.x - bx) < 25f) np = true;
                    sb.Append(" " + (bx - home).ToString("0") + (OnCooldown(bg.GetInstanceID()) ? "C" : "") + (np ? "P" : "") + (TooLateFor(bx, home) ? "L" : ""));
                }
                Plugin.Log(sb.ToString());
            }
            Status = (feast ? "Feast: waiting (deer " + (am != null ? am.counters[4] : -1) + ", " : "army1: waiting (") + archersMade + " archers, " + coins + " coins)";
            if (Mathf.Abs(px - home) > 3f) Push("walkto " + F(home) + " 1 6"); else Push("wait 1");
        }

        /// <summary>Furthest safe x on one side: a bit inside the nearest inner portal (enemies spawn there).</summary>
        static float PortalLimit(int side)
        {
            float px = GameState.PX, best = side < 0 ? -1e6f : 1e6f;
            foreach (var p in AllPortals())
            {
                float x = p.transform.position.x;
                if (side < 0 && x < px && x > best) best = x;
                if (side > 0 && x > px && x < best) best = x;
            }
            if (Mathf.Abs(best) > 1e5f) best = px + side * 60f;
            return best - side * 15f;
        }

        /// <summary>
        /// ON_THE_FOURTH_DAY: the 10th hunted deer must fall on day counter 3. Archers only hunt in safe daytime and
        /// deer flee from the rider -> ride around a deer and push it towards the camp, following a deer schedule.
        /// </summary>
        bool FeastStep(bool army1 = false)
        {
            var k = Managers.kingdom; var am = Managers.achievements;
            if (am == null || am.counters == null) return false;
            int dayC = am.counters[1], deer = am.counters[4];
            float px = GameState.PX, home = k.campfirePosition, hour = GameState.Hour;
            int archers = UnityEngine.Object.FindObjectsOfType<Archer>().Length;
            if (!k.isDaytime || hour > k.dayEnd - 4f || archers < 2 || dayC > 3) { FeastWhy("time/archers/day: day=" + k.isDaytime + " h" + hour.ToString("0.0") + " archers " + archers + " dayC " + dayC); return false; }
            var en = NearestEnemy(px);
            if (en != null && Mathf.Abs(en.transform.position.x - px) < 15f) return false;
            int allowed = dayC == 0 ? 3 : dayC == 1 ? 6 : dayC == 2 ? 9 : 10;   // never reach 10 before day counter 3
            if (!army1 && deer >= allowed) { FeastWhy("schedule full " + deer + "/" + allowed); return false; }
            // guide: ride out past a whole group of deer (7-10), then walk back - the herd flees ahead into the archers
            float l = WallEdge(-1, home), r = WallEdge(1, home);
            int[] cnt = new int[2]; float[] far = { home, home };
            foreach (var d in Resources.FindObjectsOfTypeAll<Deer>())
            {
                if (d == null || d.hideFlags != HideFlags.None || !d.transform.root.gameObject.activeSelf) continue;
                float x = d.transform.position.x;
                if ((x > l && x < r) || Mathf.Abs(x - home) > Mathf.Max(110f, (x < home ? home - l : r - home) + 50f)) continue;   // up to 50 beyond a far forest wall (deer gather right behind it)
                int si = x < home ? 0 : 1;
                cnt[si]++;
                if (Mathf.Abs(x - home) > Mathf.Abs(far[si] - home)) far[si] = x;
            }
            int s2 = cnt[0] >= cnt[1] ? 0 : 1;
            // archers roam up to the outermost wall: herd on the side with the far (forest) wall - that is where they hunt
            float reachL = home - l, reachR = r - home;
            if (reachR > 30f && reachR > reachL + 10f && cnt[1] > 0) s2 = 1;
            else if (reachL > 30f && reachL > reachR + 10f && cnt[0] > 0) s2 = 0;
            if (cnt[s2] == 0) { FeastWhy("no deer outside walls within 110 (L " + cnt[0] + " R " + cnt[1] + ", walls " + l.ToString("0") + "/" + r.ToString("0") + ", total deer objects " + Resources.FindObjectsOfTypeAll<Deer>().Length + ")"); return false; }
            int side = s2 == 0 ? -1 : 1;
            float behind = far[s2] + side * 8f;
            if (_herdOut && TooLateFor(behind, home)) { FeastWhy("herd target x" + behind.ToString("0") + " too far for today"); return false; }   // day-2 game over 137 out at midnight
            if (!_deerTypeLogged)
            {
                _deerTypeLogged = true;
                var dt = typeof(Deer); var sb = new System.Text.StringBuilder("DEER TYPE base=" + dt.BaseType + " |");
                foreach (var m in dt.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly)) sb.Append(" " + m.Name);
                var d0 = UnityEngine.Object.FindObjectOfType<Deer>();
                if (d0 != null) { sb.Append(" | fields:"); for (var t = dt; t != null && t != typeof(MonoBehaviour); t = t.BaseType) foreach (var f in t.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly)) { object v = null; try { v = f.GetValue(d0); } catch { } if (v == null || v is float || v is int || v is bool || v.GetType().IsEnum || v is string) sb.Append(" " + t.Name + "." + f.Name + "=" + v); else { var c = v as Component; sb.Append(" " + t.Name + "." + f.Name + "=" + (c != null ? c.GetType().Name : v.GetType().Name)); } } }
                Plugin.Log(sb.ToString());
            }
            if (Time.time >= _herdTraceAt)
            {
                _herdTraceAt = Time.time + 10f;
                var dx = new System.Collections.Generic.List<string>(); foreach (var d in UnityEngine.Object.FindObjectsOfType<Deer>()) dx.Add(d.transform.position.x.ToString("0"));
                float amin = 1e6f, amax = -1e6f; foreach (var ar in UnityEngine.Object.FindObjectsOfType<Archer>()) { amin = Mathf.Min(amin, ar.transform.position.x); amax = Mathf.Max(amax, ar.transform.position.x); }
                Plugin.Log("HERD TRACE d" + dayC + " h" + hour.ToString("0.0") + " king x" + px.ToString("0") + " out=" + _herdOut + " target x" + (far[s2] + side * 8f).ToString("0") + " | deer at " + string.Join(",", dx.ToArray()) + " | archers x" + amin.ToString("0") + ".." + amax.ToString("0") + " | killed " + deer);
            }
            Status = "Feast: herd " + cnt[s2] + " deer (" + deer + "/10, day counter " + dayC + ", allowed " + allowed + ")";
            _safeMode = true;
            if (_herdOut && (px - home) * side >= (behind - home) * side - 2f) _herdOut = false;   // reached the far end: drive back
            if (!_herdOut && Mathf.Abs(px - home) < 10f) _herdOut = true;                        // back home: next round
            if (_herdOut) { Push("goto " + F(behind) + " 1.5 " + F(10f + Mathf.Abs(behind - px) * 0.5f)); return true; }
            Push("walkto " + F(home + side * 6f) + " 2 " + F(10f + Mathf.Abs(px - home)));      // walk (not gallop) so the herd stays ahead
            return true;
        }
        bool _herdOut = true;
        float _feastWhyAt, _herdTraceAt;
        static bool _deerTypeLogged;
        void FeastWhy(string why) { if (Time.time < _feastWhyAt) return; _feastWhyAt = Time.time + 10f; Plugin.Log("FEAST WHY d" + GameState.Day + " h" + GameState.Hour.ToString("0.0") + ": " + why); }

        /// <summary>
        /// Late-game survival = fully upgraded walls ("maxed two walls per side" - forum). Spend surplus coins on
        /// stone tech, a second wall per side and wall upgrades (innermost first).
        /// </summary>
        bool DefenseStep()
        {
            var k = Managers.kingdom;
            int day = GameState.Day; float hour = GameState.Hour, px = GameState.PX, home = k.campfirePosition;
            if (day < 3 || !k.isDaytime || hour > k.dayEnd - 5f) return false;
            var en = NearestEnemy(px);
            if (en != null && Mathf.Abs(en.transform.position.x - px) < 15f) return false;
            int coins = GameState.Coins;
            var payables = UnityEngine.Object.FindObjectsOfType<Payable>();
            int workers = UnityEngine.Object.FindObjectsOfType<Worker>().Length;
            // stone tech (needed for wall levels 3+) - morning trip to the mason shrine
            if (Managers.techUpgrades != null && !Managers.techUpgrades.stoneBuilding && day >= 4 && hour < k.dayEnd - 9f)
            {
                var shrine = MasonShrine(home);
                if (shrine != null && coins >= shrine.price + 3 && Mathf.Abs(shrine.transform.position.x - home) < 220f)
                { Status = "Defence: mason shrine (stone)"; Cool(shrine.GetInstanceID(), 30f); Push("goto " + F(PayX(shrine)) + " 0.3 120"); Push("payid " + shrine.GetInstanceID() + " " + F(PayX(shrine))); Push("goto " + F(home) + " 1 40"); return true; }
            }
            if (workers < 1) return false;
            // Archers always stand at the OUTERMOST wall of their side -> that wall must be the strongest one.
            // 1. upgrade the outermost wall of each side (weakest side first)
            Payable best = null; int bestLvl = 99;
            for (int side = -1; side <= 1; side += 2)
            {
                Wall outer = OuterWall(side, home);
                if (outer == null) continue;
                var up = UpgradeOf(payables, outer);
                if (up != null && up.price <= coins - 3 && outer.level < bestLvl) { bestLvl = outer.level; best = up; }
            }
            if (best != null) { Status = "Defence: upgrade outer wall (L" + bestLvl + ", " + best.price + ")"; PayAt(best); return true; }
            // 2. a second wall further out only once the outer wall is stone (level 3+) - otherwise the archers move to a weak wall
            for (int side = -1; side <= 1; side += 2)
            {
                Wall outer = OuterWall(side, home);
                if (outer == null || outer.level < 3 || WallsOnSide(side, home) >= 2) continue;
                var w = WallSpotOnSide(payables, home, side);
                if (w != null && coins >= w.price + 8) { Status = "Defence: 2nd wall " + (side < 0 ? "left" : "right"); PayAt(w); return true; }
            }
            return false;
        }

        /// <summary>
        /// An enemy got inside the walls (e.g. a boss that stays after dawn): the king keeps to the far side instead of
        /// running "home" into it, and waits there until the archers have dealt with it.
        /// </summary>
        bool AvoidIntruder()
        {
            var k = Managers.kingdom; float px = GameState.PX, home = k.campfirePosition;
            float l = WallEdge(-1, home), r = WallEdge(1, home);
            Enemy worst = null; float wd = float.MaxValue;
            foreach (var e in UnityEngine.Object.FindObjectsOfType<Enemy>())
            {
                if (!IsLiveEnemy(e)) continue;
                float ex = e.transform.position.x;
                if (ex <= l || ex >= r) continue;                    // only intruders
                float d = Mathf.Abs(ex - px);
                if (d < wd) { wd = d; worst = e; }
            }
            // breach (boss or 3+ intruders anywhere inside): ride out 30 beyond the wall away from them and STAY there -
            // d19/d21: the king returned for chores while the boss was 25 away and lost the crown
            int nIn = 0; float sumX = 0f; bool bossIn = false;
            foreach (var e2 in UnityEngine.Object.FindObjectsOfType<Enemy>())
            {
                if (!IsLiveEnemy(e2)) continue; float ex2 = e2.transform.position.x;
                if (ex2 <= l || ex2 >= r) continue;
                nIn++; sumX += ex2; if (e2.GetComponent<Boss>() != null) bossIn = true;
            }
            if ((bossIn || nIn >= 3) && Managers.kingdom.isDaytime && GameState.Hour < Managers.kingdom.dayEnd - 1f)   // outside at night is worse
            {
                float mx = sumX / Mathf.Max(1, nIn);
                if (_breachSide == 0 || Time.time > _breachUntil) _breachSide = mx > home ? -1 : 1;
                // the way out must be free: goto aborts with an enemy ahead (d17: target 32 behind the boss, king froze at x-9)
                System.Func<int, bool> blocked = sd => { float tg = sd < 0 ? l - 30f : r + 30f; foreach (var e3 in UnityEngine.Object.FindObjectsOfType<Enemy>()) { if (!IsLiveEnemy(e3)) continue; float x3 = e3.transform.position.x; if ((x3 - px) * sd > -2f && (x3 - tg) * sd < 0f) return true; } return false; };
                if (blocked(_breachSide)) _breachSide = -_breachSide;
                if (blocked(_breachSide)) _breachSide = 0;   // both ways blocked: fall back to the normal keep-away
                if (_breachSide != 0) { _breachUntil = Time.time + 20f;
                float bt = _breachSide < 0 ? l - 30f : r + 30f;
                _safeMode = true;
                Status = "Breach: " + nIn + " intruders" + (bossIn ? " + boss" : "") + " - wait outside at " + bt.ToString("0");
                if (Mathf.Abs(px - bt) > 3f) Push("goto " + F(bt) + " 1 6"); else Push("wait 1");
                return true; }
            }
            if (worst == null || wd > 22f) return false;
            float ix = worst.transform.position.x;
            float target = ix > home ? l + 1.5f : r - 1.5f;      // far side, still inside the walls
            if (Mathf.Abs(target - ix) < 12f) target = ix > home ? l - 10f : r + 10f;   // too close anyway -> beyond the wall
            _safeMode = true;
            Status = "Intruder inside the walls - keep away (" + worst.name.Replace("(Clone)", "") + ")";
            if (Mathf.Abs(px - target) > 2f) Push("goto " + F(target) + " 1 4"); else Push("wait 1");
            return true;
        }

        /// <summary>Level of an existing tower behind a tower upgrade payable (0 = empty tower spot).</summary>
        static int TowerLevelOf(Payable p)
        {
            var t = p.GetComponent<Tower>() ?? (p.transform.parent != null ? p.transform.parent.GetComponent<Tower>() : null);
            return t != null ? t.level : 0;
        }

        /// <summary>Target level of the outer walls per day (boss nights get much harder from ~day 10 and ~day 25).</summary>
        static int WallTarget(int day) { return day >= 14 ? 4 : day >= 9 ? 3 : day >= 4 ? 2 : 1; }

        /// <summary>Buys the next scheduled defence item, or saves for it (patrol for taxes, pick up coins). true = acted.</summary>
        bool WallSchedule()
        {
            var k = Managers.kingdom;
            int day = GameState.Day; float hour = GameState.Hour, px = GameState.PX, home = k.campfirePosition;
            if (day < 4 || !k.isDaytime || hour > k.dayEnd - 4f) return false;
            var en = NearestEnemy(px);
            if (en != null && Mathf.Abs(en.transform.position.x - px) < 15f) return false;
            bool noBuilders = UnityEngine.Object.FindObjectsOfType<Worker>().Length < 1;   // walls need builders - but the army must still grow
            int coins = GameState.Coins - (Mode == "master" ? AssaultReserve(false) : 0);   // castle 5 / shields / banner first
            var payables = UnityEngine.Object.FindObjectsOfType<Payable>();
            Payable item = null; string what = null;
            // 0. farms = the only income that scales; they come first from day 6
            if (UseFarms && day >= 5 && UnityEngine.Object.FindObjectsOfType<Archer>().Length >= 10 && !FarmsExposed(home)) { var farm = FarmTarget(payables, home);   /* exposed farm: the wall beyond it first (farmers died, 1 left on day 22) */ if (farm != null) { item = farm; what = farm.name.StartsWith("Tree") ? "farmland (cut tree)" : "farm"; } }
            // 0b. a farm outside the walls loses its farmers every night: next wall goes up beyond the farm
            if (UseFarms && item == null) { var fw = FarmWall(payables, home); if (fw != null && fw.name.StartsWith("Tree") && coins >= fw.price + 4) _farmWallTrees++;
            _farmWallTree = fw != null && fw.name.StartsWith("Tree") ? fw : null;
            if (fw != null) { item = fw; what = (fw.name.StartsWith("Tree") ? "farm wall (cut tree" : "wall beyond the farm (") + " @" + F(fw.transform.position.x) + " edges " + F(WallEdge(-1, home)) + "/" + F(WallEdge(1, home)) + ")"; } }
            // 1. stone tech first (wall levels 3+ need it)
            if (item == null && Managers.techUpgrades != null && !Managers.techUpgrades.stoneBuilding)
            {
                var shrine = MasonShrine(home);
                if (shrine != null && Mathf.Abs(shrine.transform.position.x - home) < 220f && hour < k.dayEnd - 9f) { item = shrine; what = "mason shrine (stone)"; }
            }
            // 2. outer wall of the weaker side below today's target
            if (item == null)
            {
                int target = WallTarget(day), bestLvl = 99; if (MusterPhase()) target = Mathf.Min(target, 2);
                for (int side = -1; side <= 1; side += 2)
                {
                    var outer = OuterWall(side, home);
                    if (outer == null || outer.level >= target) continue;
                    var up = UpgradeOf(payables, outer);
                    if (up != null && outer.level < bestLvl) { bestLvl = outer.level; item = up; what = "outer wall " + (side < 0 ? "left" : "right") + " L" + outer.level + "->" + (outer.level + 1); }
                }
            }
            // 3. towers next to the outer walls: archers in a guard slot are immune to troll/boss hits
            // (guides say "no towers" for fast wins, but without them a boss broke in on day 27 and took the crown)
            if (item == null && day >= 9 && !MusterPhase() && UseTowers)
            {
                int ttarget = day >= 20 ? 3 : day >= 14 ? 2 : 1, bestT = 99;
                for (int side = -1; side <= 1; side += 2)
                {
                    float outerX = WallEdge(side, home);
                    // best tower payable on this side inside the outer wall: unbuilt spot (Tower0*) or upgrade of a low tower
                    foreach (var p in payables)
                    {
                        if (!(p is PayableUpgrade) || !p.name.StartsWith("Tower") || !SafeCanPay(p) || OnCooldown(p.GetInstanceID())) continue;
                        float rel = (p.transform.position.x - home) * side, outerRel = (outerX - home) * side;
                        if (rel <= 0 || rel > outerRel + 0.5f) continue;
                        int lvl = TowerLevelOf(p);
                        if (lvl >= ttarget || lvl >= bestT) continue;
                        bestT = lvl; item = p; what = "tower " + (side < 0 ? "left" : "right") + " L" + lvl + "->" + (lvl + 1);
                    }
                }
            }
            bool tooEarly = item != null && item.name.StartsWith("Mason") && hour < 7f;   // trolls still about at dawn
            if (noBuilders && item != null && !item.name.StartsWith("Mason")) item = null;   // nothing gets built without workers
            // guide: archers first. While the army is below today's target and coins are plentiful, recruit/arm nearby
            // beggars before long trips (the mason shrine trip took 10 game hours with 38 coins in the purse)
            {
                int arNow = UnityEngine.Object.FindObjectsOfType<Archer>().Length;
                if (arNow < Mathf.Min(3 * day + 6, LiveInnerPortals() == 1 ? FinalArchers : 20) && hour < k.dayEnd - 5f && GameState.Coins >= (item != null ? item.price : 0) + 6)
                {
                    int pe = UnityEngine.Object.FindObjectsOfType<Peasant>().Length, disp = 0; PayableShop bw = null, hm = null;
                    foreach (var py in payables) { var sh = py as PayableShop; if (sh == null) continue; disp += sh.GetItemCount(); if (sh.name.Contains("Bow")) bw = sh; if (sh.name.Contains("Hammer")) hm = sh; }
                    int wk = UnityEngine.Object.FindObjectsOfType<Worker>().Length;
                    if (pe > disp + ShieldsWaiting() && hm != null && wk < (day >= 6 ? 3 : 2) && SafeCanPay(hm)) { Status = "Army first: buy hammer"; PayAt(hm); return true; }
                    if (pe > disp + ShieldsWaiting() && bw != null && SafeCanPay(bw)) { Status = "Army first: buy bow"; PayAt(bw); return true; }
                    if (pe < disp + 3 && pe < 5)
                    {
                        var bg = NearestBeggar(px, home - 100f, home + 100f);
                        if (bg != null) { Cool(bg.GetInstanceID(), 10f); Status = "Army first: recruit"; Recruit(bg); return true; }
                    }
                }
            }
            bool farmWallItem = what != null && (what.StartsWith("farm wall") || what.StartsWith("wall beyond the farm"));   // income first: the assault reserve kept 1-coin trees waiting for days
            if (farmWallItem && item != null && GameState.Coins >= item.price + 4 && !tooEarly) coins = GameState.Coins;
            if (item != null && coins >= item.price + (day >= 10 ? 6 : 4) && !tooEarly)   // keep a small purse: coins are knocked out before the crown
            {
                Status = "Defence: " + what + " (" + item.price + ")";
                if (item.name.StartsWith("Mason")) { Cool(item.GetInstanceID(), 30f); Push("goto " + F(PayX(item)) + " 0.3 120"); Push("payid " + item.GetInstanceID() + " " + F(PayX(item))); Push("goto " + F(home) + " 1 40"); }
                else { if (item.name.StartsWith("Tree") || what.StartsWith("wall beyond the farm")) Cool(item.GetInstanceID(), 120f); PayAt(item); }
                return true;
            }
            // while saving the army must keep growing: bows for idle peasants, then recruit beggars (hand-over)
            int archersNow = UnityEngine.Object.FindObjectsOfType<Archer>().Length;
            int armyCap = PreCastleArcherCap(item != null && item.name.StartsWith("Mason") ? 20 : (Mode == "master" && GameState.Day >= 12 ? AssaultArmyCap : 30));   // guide: archers first (20-30 by day 7)   // stone tech first: castle 5 / knights depend on it
            int armyCoins = (archersNow < MinChargeArchers ? GameState.Coins : coins) - (day >= 10 ? 4 : 0);   // crown guard   // a weak army is rebuilt even from the assault reserve
            if (archersNow < Mathf.Min(3 * day + 6, armyCap) && hour < k.dayEnd - 5f)
            {
                int peasants = UnityEngine.Object.FindObjectsOfType<Peasant>().Length, onDisplay = 0; PayableShop bow = null;
                PayableShop hammer = null;
                foreach (var py in payables) { var sh = py as PayableShop; if (sh == null) continue; onDisplay += sh.GetItemCount(); if (sh.name.Contains("Bow")) bow = sh; if (sh.name.Contains("Hammer")) hammer = sh; }
                int workersNow = UnityEngine.Object.FindObjectsOfType<Worker>().Length;
                if (peasants > onDisplay + ShieldsWaiting() && hammer != null && workersNow < (day >= 6 ? 3 : 2) && SafeCanPay(hammer) && armyCoins >= hammer.price && Affordable(hammer.price)) { Status = "Army while saving: buy hammer"; PayAt(hammer); return true; }   // walls need builders
                { var scf = ScytheFirst(payables, home); if (scf != null && peasants > onDisplay + ShieldsWaiting() && armyCoins >= scf.price && Affordable(scf.price)) { Status = "Army while saving: buy scythe (farm)"; PayAt(scf); return true; } }
                if (peasants > onDisplay + ShieldsWaiting() && bow != null && SafeCanPay(bow) && armyCoins >= bow.price && Affordable(bow.price)) { Status = "Army while saving: buy bow"; PayAt(bow); return true; }
                if (peasants < onDisplay + 2 && peasants < 4 && armyCoins >= 3)
                {
                    var b = NearestBeggar(px, home - 150f, home + 150f);
                    if (b != null) { Cool(b.GetInstanceID(), 10f); Status = "Army while saving: recruit"; Recruit(b); return true; }
                }
            }
            if (item == null) return false;                 // nothing to save for: the rest of the brain spends
            // save: collect coins and taxes instead of spending
            if (CollectOutside("Saving for " + what, home, px)) return true;
            var c = NearestCoin(px, home - 40f, home + 40f);
            if (c != null) { Cool(c.GetInstanceID(), 30f); Status = "Saving for " + what + ": coin"; Push("goto " + F(c.transform.position.x) + " 0.3 15"); return true; }
            Status = "Saving for " + what + " (" + coins + "/" + (item.price + 4) + ")";
            float l = WallEdge(-1, home), r = WallEdge(1, home);
            Push("walkto " + F(px < home ? r - 1f : l + 1f) + " 1 20");   // ride along the walls past the archers (taxes)
            return true;
        }

        /// <summary>
        /// Castle levels above 3 cut the daily chest (level 0-3: 5-7 coins, level 4: 4, level 5-6: 1) - only the assault
        /// phase needs them (knights). Payable "CastleN" builds castle level N.
        /// </summary>
        public static bool CastleAllowed(string payableName)
        {
            var b = Plugin.Instance != null ? Plugin.Instance.Brain : null;
            if (b == null) return true;
            int n;
            if (!(payableName.Length > 6 && int.TryParse(payableName.Substring(6, 1), out n))) return true;
            if (b.Mode != "master") return n <= 3;
            // master: castle 4 cuts the daily chest (5-7 -> 4, castle 5 -> 1). Bank first, then buy castle 4, castle 5
            // and the shields in one go.
            if (n == 4) return GameState.Coins >= b.BankTarget();
            return n <= 5;
        }

        public static Wall OuterWall(int side, float home)
        {
            Wall best = null; float bd = -1f;
            foreach (var w in UnityEngine.Object.FindObjectsOfType<Wall>())
            {
                if (!w.isIntact) continue;
                float rel = (w.transform.position.x - home) * side;
                if (rel > 0 && rel > bd) { bd = rel; best = w; }
            }
            return best;
        }

        static Payable UpgradeOf(Payable[] payables, Wall w)
        {
            foreach (var p in payables)
            {
                if (!(p is PayableUpgrade) || !SafeCanPay(p)) continue;
                if (p.gameObject == w.gameObject || (p.transform.parent != null && p.transform.parent.gameObject == w.gameObject)) return p;
            }
            // far walls: their upgrade payable is inactive (FindObjectsOfType skips it, isActiveAndEnabled false) - a new outer wall
            // stayed at L1 for 10 days (castle fell on day 24). Search all objects; the payable activates when the king arrives.
            foreach (var p in Resources.FindObjectsOfTypeAll<PayableUpgrade>())
            {
                if (p == null || p.hideFlags != HideFlags.None || !p.gameObject.scene.IsValid()) continue;
                if (!(p.gameObject == w.gameObject || (p.transform.parent != null && p.transform.parent.gameObject == w.gameObject))) continue;
                bool cp = false; try { cp = p.CanPay(); } catch { }
                if (cp) return p;
            }
            return null;
        }

        /// <summary>Farms = the main mid-game income. Build a farmhouse near the camp and staff it with farmers.</summary>
        bool EconomyStep()
        {
            var k = Managers.kingdom;
            int day = GameState.Day; float hour = GameState.Hour, px = GameState.PX, home = k.campfirePosition;
            if (day < 3 || !k.isDaytime || hour > k.dayEnd - 5f) return false;
            var en = NearestEnemy(px);
            if (en != null && Mathf.Abs(en.transform.position.x - px) < 15f) return false;
            int coins = GameState.Coins;
            var payables = UnityEngine.Object.FindObjectsOfType<Payable>();
            // merchant: one payment = a whole shop restocked for free (forum tip: pay him on every visit)
            var merchant = Find(payables, x => x is Merchant && SafeCanPay(x) && Mathf.Abs(x.transform.position.x - home) < 60f, px);
            if (merchant != null && UseMerchant && coins >= merchant.price + 2 && UnityEngine.Object.FindObjectsOfType<Worker>().Length <= 3) {
                // he keeps walking and only halts once the king is close (game: ShouldHalt = player in his scanner range).
                // Paying at his old position left the king standing around (user observation): catch him first.
                float mx = merchant.transform.position.x;
                if (Mathf.Abs(mx - px) > 2.5f) { Status = "Economy: catch the merchant"; Push("goto " + F(mx) + " 1 8"); return true; }
                Status = "Economy: pay the merchant (" + merchant.price + ")"; Cool(merchant.GetInstanceID(), 6f); Push("payid " + merchant.GetInstanceID() + " " + F(mx)); return true;
            }
            PayableShop scythe = null; int onDisplay = 0;
            foreach (var py in payables) { var sh = py as PayableShop; if (sh == null) continue; onDisplay += sh.GetItemCount(); if (sh.name.Contains("Scythe")) scythe = sh; }
            if (scythe == null) return false;                               // castle level 2+ needed
            int farmsBuilt = 0;
            foreach (var fh in UnityEngine.Object.FindObjectsOfType<Farmhouse>()) if (fh.level > 0 && Mathf.Abs(fh.transform.position.x - home) < 60f) farmsBuilt++;
            bool farmBuilt = farmsBuilt > 0;
            int farmersNow = UnityEngine.Object.FindObjectsOfType<Farmer>().Length;
            if (farmsBuilt == 0 || (farmsBuilt == 1 && farmersNow >= 3 && day >= 12))
            {
                var farm = FarmTarget(payables, home);
                if (farm != null && !farm.name.StartsWith("Farmhouse")) farm = null;
                if (farm != null && coins >= farm.price + (day >= 10 ? 6 : 1)) { Status = "Economy: build farm (" + farm.price + ")"; PayAt(farm); return true; }
                if (!farmBuilt) return false;
            }
            int farmers = UnityEngine.Object.FindObjectsOfType<Farmer>().Length;
            int peasants = UnityEngine.Object.FindObjectsOfType<Peasant>().Length;
            if (farmers < Mathf.Min(FarmerTarget, 6 * farmsBuilt) && (!FarmsExposed(home) || _farmWallTrees >= FarmWallTreeCap) && peasants > onDisplay && SafeCanPay(scythe) && coins >= scythe.price + 1 && Affordable(scythe.price))
            { Status = "Economy: buy scythe (farmers " + farmers + ")"; PayAt(scythe); return true; }
            return false;
        }

        public int KnightArmor = 5;   // day-17 charge: knights with 1-3 coins reached the portal, fought 3 h, failed, escorts died at dusk   // knights pick up coins themselves (often 8/8 in the logs); our coins are needed for banners
        public bool UseMerchant = true;   // main: a random shop refilled for 4 coins - bows, hammers, scythes and (castle 5) shields are all useful
        // Farms (tree clearing + wall beyond the farm + scythes) cost more than they earned in tests: the army stayed
        // at ~12 archers by day 30 instead of 25-30. Off by default.
        public bool UseFarms = true;   /* retry 2026-11-07: only from day 10 with 18+ archers, no farm walls (those cleared beggar camps); forum: 1 farm + 4 farmers carries the late game */     // tested twice: farm runs had ~9 archers on day 20 (vs ~25) - clearing for the farm wall destroys beggar camps
        public bool FarmClearTrees = true;   // only a few trees (<= 4) for a spot right in front of the walls
        public int FarmerTarget = 6;   // guide (Safe in X): farm on day 5, 6 farmers on day 6 (30 coins)
        Payable _farmWallTree;
        public int FarmWallTreeCap = 12;   // seed 73147089: 7+ trees between the farm (22) and the wall slot at 34 - cap 6 stopped one tree short
        int _farmWallTrees;   // 4 coins every other day = ~half of the late-game income; not worth it
        /// THE_TENTH_DAY (a portal destroyed by day 10, guide: castle max + 1 knight, charge on day 8 after the night):
        /// while it is missing the master run rushes castle 5 and one knight before day 11.
        public bool TenthRush { get { return Mode == "master" && GameState.Day <= 10 && UnityEngine.Object.FindObjectsOfType<Archer>().Length >= 12; } }   // kept after the achievement: the early castle/knight rush gave 3 portals by day 13 (Safe in 35 run); without it knights came on day ~22   // castle-first with a small army starved it (10 archers on day 10) and never made day 10
        int KnightGoal { get { return TenthRush ? 1 : KnightTarget; } }
        int ChargeArchers { get { return TenthRush ? 10 : MinChargeArchers; } }
        public bool UseCatapults = false;   // guide + logs: big enemies throw our catapult boulders back over the wall (378 archer hits in one run)
        public int KnightTarget = 4;   // 4 shield shops, one knight each
        public int BlitzKnights = 4, BlitzLatestDay = 17;
        /// <summary>Forum (user): towers are a red herring - the gold is better spent on recruits and bows, towers at the front wall
        /// become useless after expanding, and they hem in farmland (fields stretch 4-6 plots if nothing blocks them).</summary>
        public static bool UseTowers = false;
        public bool _blitz; int _homeLogDay, _bossSkipLog;   // 3 knights destroy portals reliably; every shield (6) is a banner payment less at castle 5 (~1 coin/day)

        /// <summary>Recruit a beggar: hand-over (coin never touches the ground) only in the challenge run (Eighth Day);
        /// elsewhere a normal tap, which works more reliably.</summary>
        void Recruit(Beggar b)
        {
            if (Mode == "master" && UnityEngine.Object.FindObjectsOfType<Peasant>().Length >= 3) { Cool(b.GetInstanceID(), 30f); Push("wait 0.3"); return; }   // enough idle recruits
            // far beggars (camps 80+ away): gallop close first - walking (speed 2) with a 25 s timeout never arrived
            float bx = b.transform.position.x, dist = Mathf.Abs(bx - GameState.PX);
            if (dist > 12f) Push("goto " + F(bx + (GameState.PX < bx ? -4f : 4f)) + " 1.5 " + F(Mathf.Max(30f, dist * 0.6f)));
            if (RunType == "challenge") { Push("walkto " + F(bx) + " 0.3 25"); Push("handtap " + b.GetInstanceID()); Push("wait 1.5"); }
            else
            {
                if (RunType == "early") Push("slow 12");   // at 32x the king stops 2.5 units short and the coin lands out of the beggar's reach (8 coins came back in one run)
                Push("walkto " + F(bx) + " 0.8 25"); Push("tap 1"); Push("wait 2.5");
                // the whole camp in one trip: other beggars standing close by get a coin too (up to 3 per trip)
                if (GameState.Coins >= 3)   // a second beggar of the camp costs 1 coin (user: only one was recruited)
                {
                    int extra = 0;
                    foreach (var o in UnityEngine.Object.FindObjectsOfType<Beggar>())
                    {
                        if (o == b || extra >= 2 || GameState.Coins < (RunType == "early" ? 2 + extra : 3 + extra)) continue;
                        float ox = o.transform.position.x;
                        if (Mathf.Abs(ox - bx) > 12f || OnCooldown(o.GetInstanceID())) continue;
                        Cool(o.GetInstanceID(), 10f); extra++;
                        if (RunType == "early") Push("slow 10");
                        Push("walkto " + F(ox) + " 0.8 10"); Push("tap 1"); Push("wait 2.5");
                    }
                }
            }
        }
        public int AssaultArmyCap = 40;   // blitz: 4 knights x 4 escorts + 10 at home
        public int MasterRunEndDay = 40;   // after day 40 no "Safe in X" is reachable (runs with all portals destroyed continue)
        public int MinChargeArchers = 12;   // 16 blocked charges for days in weaker runs; escort = 4 per knight
        public float GrassStrip = 30f;   // tree-free strip in front of the outer walls (rabbits / hunting income)

        /// <summary>
        /// Horse care (tips from the user): the fast horse (3 coins) gallops a bit faster and much longer; a horse that
        /// stands still on grass eats and recovers stamina faster. Buy the fast horse early if it is near, and let the
        /// horse graze when stamina is low and nothing is happening nearby.
        /// </summary>
        /// <summary>
        /// Hunting income (tip from the user): rabbits live in tall grass, which only grows on cleared land. Keep a strip
        /// of ~30 units in front of each outer wall free of trees so rabbits appear within the archers' reach. At most one
        /// tree per side and day, only from spare coins.
        /// </summary>
        bool GrassStep()
        {
            if (KnightReadyWindow()) return false;   // the king outside the walls blocked the morning charge (days 18-21)
            var k = Managers.kingdom;
            int day = GameState.Day; float hour = GameState.Hour, px = GameState.PX, home = k.campfirePosition;
            if (day < 10 || !k.isDaytime || hour < 8f || hour > k.dayEnd - 6f) return false;
            if (UnityEngine.Object.FindObjectsOfType<Worker>().Length < 2) return false;
            int spare = GameState.Coins - (Mode == "master" ? AssaultReserve(true) : 0);
            var payables = UnityEngine.Object.FindObjectsOfType<Payable>();
            for (int side = -1; side <= 1; side += 2)
            {
                if (OnCooldown(777100 + side) || !FieldClear(home, side)) continue;
                float outer = WallEdge(side, home), forest = side < 0 ? k.leftForest : k.rightForest;
                if ((forest - outer) * side >= GrassStrip) continue;
                Payable tree = null; float td = float.MaxValue;
                foreach (var p in payables)
                {
                    if (!p.name.StartsWith("Tree") || OnCooldown(p.GetInstanceID()) || !SafeCanPay(p)) continue;
                    float rel = (p.transform.position.x - outer) * side;
                    if (rel < 0f || rel > GrassStrip + 10f) continue;
                    if (rel < td) { td = rel; tree = p; }
                }
                if (tree == null || spare < tree.price + 4) continue;
                Cool(777100 + side, 200f);   // ~ one game day
                Cool(tree.GetInstanceID(), 120f);
                Status = "Grass for rabbits " + (side < 0 ? "left" : "right") + ": cut tree (forest " + ((forest - outer) * side).ToString("0") + " from the wall)";
                PayAt(tree); return true;
            }
            return false;
        }

        bool HorseStep()
        {
            var k = Managers.kingdom; var p = GameState.Player;
            int day = GameState.Day; float hour = GameState.Hour, px = GameState.PX, home = k.campfirePosition;
            if (!k.isDaytime || hour > k.dayEnd - 4f) return false;
            var en = NearestEnemy(px);
            bool quiet = en == null || Mathf.Abs(en.transform.position.x - px) > 40f;
            // 1. fast horse: days 0-3, within 90 of the camp, 3 coins + purse
            bool ridingFast = false; foreach (var st0 in p.GetComponentsInChildren<Steed>()) if (st0.name.Contains("Fast")) ridingFast = true;
            if (!ridingFast && quiet && !OnCooldown(777001))
            {
                foreach (var st in UnityEngine.Object.FindObjectsOfType<Steed>())
                {
                    if (!st.name.Contains("Fast") || st.transform.parent == p.transform) continue;
                    // any day (user: it rode past the black horse without buying it): early near the camp, later whenever we pass close by
                    float sx = st.transform.position.x;
                    bool near = (day <= 3 && Mathf.Abs(sx - home) <= 90f) || Mathf.Abs(sx - px) <= 30f;
                    if (!near || !SafeCanPay(st) || GameState.Coins < st.price + (day >= 10 ? 6 : 2)) continue;
                    Cool(777001, 60f);
                    Status = "Fast horse (" + st.price + ")";
                    PayAt(st); return true;
                }
            }
            // 2. graze: low stamina, daytime, quiet -> stand still a moment so the horse eats
            if (p.stamina < 0.25f && quiet && day >= 1 && !OnCooldown(777002))
            {
                Cool(777002, 40f);
                Status = "Horse grazing (stamina " + p.stamina.ToString("0.00") + ")";
                Push("wait 4"); return true;
            }
            return false;
        }
        public float ForwardGap = 130f;   // only where a charge cannot finish before dusk (gap > ~130 at ~13 u/h); 9999 earlier: forward walls towards living portals made runs worse (archers spread thin, coins spent); only used for dead, uncrumbled portals

        /// <summary>The game's PortalsDestroyed flag (all inner portals gone): the run continues to the final wave / win.</summary>
        /// <summary>Largest X of a still missing "Safe in X" (a win on day d unlocks every X >= d); 0 = all done.</summary>
        static int SafeTargetDay()
        {
            int t = 0;
            foreach (int x in new[] { 25, 30, 35, 40 }) if (Campaign.Missing("SAFE_IN_" + x)) t = x;
            return t;
        }

        static int GrassCount()
        {
            try { var gm = UnityEngine.Object.FindObjectOfType<GrassManager>(); return gm != null ? gm.tallGrassPatchesCount : -1; } catch { return -1; }
        }

        static bool PortalsAllDestroyed()
        {
            try { var f = Managers.achievements.flags; return f != null && f.Length > 7 && f[7]; } catch { return false; }
        }

        /// <summary>Every inner portal is at 0 HP (some may not have crumbled yet).</summary>
        static bool InnerPortalsDead()
        {
            int alive = 0, total = 0;
            foreach (var po in AllPortals())
            {
                if (po.outerSpawner) continue;
                total++;
                var dm = po.GetComponent<Damageable>();
                if (dm == null || dm.hitPoints > 0) alive++;
            }
            return alive == 0;
        }
        int _bossNightDay = -10, _chargeDiagDay = -1;

        /// <summary>No live enemy outside the walls within 60 units of either wall (a charge would run into it).</summary>
        /// <summary>All portals of the scene, inactive ones included: FindObjectsOfType skips inactive far objects
        /// (seed 73147089: the inner portals at 94/126 were invisible -> knights only aimed at 154/170 and never charged).</summary>
        /// <summary>Scene objects incl. inactive ones (far objects are inactive and invisible to FindObjectsOfType).</summary>
        public static T[] AllInScene<T>() where T : Component
        {
            var l = new System.Collections.Generic.List<T>();
            foreach (var o in Resources.FindObjectsOfTypeAll<T>()) if (o != null && o.hideFlags == HideFlags.None && o.gameObject.scene.IsValid()) l.Add(o);
            return l.ToArray();
        }
        /// <summary>Nearest payable mason shrine, inactive included (seed 73147089: shrine at 94 never found -> no castle 5 by day 14).</summary>
        Payable MasonShrine(float home)
        {
            Payable best = null; float bd = 1e6f;
            foreach (var x in AllInScene<PayableUpgrade>())
            {
                if (!x.name.StartsWith("Mason") || !(!x.isActiveAndEnabled || SafeCanPay(x))) continue;
                float d = Mathf.Abs(x.transform.position.x - home); if (d < bd) { bd = d; best = x; }
            }
            return best;
        }
        public static Portal[] AllPortals()
        {
            var l = new System.Collections.Generic.List<Portal>();
            foreach (var po in Resources.FindObjectsOfTypeAll<Portal>()) if (po != null && po.hideFlags == HideFlags.None && po.gameObject.scene.IsValid()) l.Add(po);
            return l.ToArray();
        }
        static bool FieldClear(float home, int side)
        {
            // a few trolls in front of the wall are no match for knights with escorts; only many enemies or a big one block
            float edge = WallEdge(side, home);
            int n = 0;
            foreach (var e in UnityEngine.Object.FindObjectsOfType<Enemy>())
            {
                if (!IsLiveEnemy(e)) continue;
                float rel = (e.transform.position.x - edge) * side;   // > 0: outside that wall
                if (rel <= -3f || rel >= 60f) continue;
                if (e.GetComponent<Boss>() != null || e.GetComponent<Ogre>() != null || e.GetComponent<Squid>() != null) return false;   // a squid throws boulders all day from ~50 out
                n++;
            }
            // several knights with escorts break through small trolls; a dead portal next to the wall keeps spawning (day 22-25: clearL never true)
            int kn0 = UnityEngine.Object.FindObjectsOfType<Knight>().Length; int cap = kn0 >= 2 ? Mathf.Max(10, 6 * kn0) : 4;   /* run d22-23: 3 knights at the right wall, clearR=False -> far portal never charged */
            if (Managers.kingdom.isDaytime && GameState.Hour < 7.5f) cap *= 2;   // dawn: the night's enemies are retreating to their portals (clearL/R false at h5, true at h9 = too late to march)
            return n <= cap;
        }   // escorts (4 per knight) + enough defenders at home   // after day 40 no "Safe in X" is reachable
        public int BurstCoins = 50;   // castle 4 (8) + castle 5 (9) + 2 shields (12) + 4 banners (16) + purse; castle 5 earns ~1 coin/day, every charge (4) must come from the bank
        /// <summary>Bank needed before castle 4: the full bank early, a smaller one from day 24 (late income ~= upkeep, the bank plateaus ~40).</summary>
        public int BankTarget() { int d = GameState.Day; if (TenthRush) return 9 + 6 + 4 + 3; return Mathf.Min(PurseCap, d >= 24 ? 38 : 40); }
        /// <summary>The coin bag overflows at ~39 coins and every spilled coin falls into the water with p=0.5 (measured: 10 coins fell by day 13). Never save above this.</summary>
        public int PurseCap = 28;   // archers toss ~8 tax coins at once when the king rides by: 34 -> 42 spilled. Keep ~10 coins headroom
        public float MaxPortalDistance = 170f;   /* 2026-11-24 search with 140: farthest portal was >= 170 on 50 maps in a row - ~160 is about the minimum, so the fixed seed (162) stays */   // far portals cost march time AND forward-wall money (tested 185: 0-2 portals by day 24); ~1 map in 30 qualifies, rerolls are cheap   // 155 matched no map (30 maps: farthest 166-238); a portal 162 out fell to a dawn charge
        bool _bootDone;   /* castle 4 (8) + castle 5 (9) + 2 shields (12) + banner (4) + purse; 60 delayed the knights by days */   // the assault (3 shields + 5-8 charges) is paid from the bank: castle 5 earns ~1 coin/day

        /// <summary>Coins the record strategy must leave alone while the assault saves for castle 4/5 and shields.</summary>
        public static int ShieldsWaitingPublic() { return ShieldsWaiting(); }

        public static int AssaultReserve() { return AssaultReserve(true); }
        /// <param name="includeBank">false: the 35-coin bank before castle 4 is not reserved (walls still get built
        /// while banking); castle 5, shields and the banner are.</param>
        public static int AssaultReserve(bool includeBank)
        {
            var b = Plugin.Instance != null ? Plugin.Instance.Brain : null;
            if (b == null || b.Mode != "master" || GameState.Day < 12) return 0;
            // final wave / all portals down: nothing left to charge - every coin goes into bows and walls
            // (day 27-36: 9 peasants idle without bows with 40 coins in the purse, final wave never beaten)
            var amR = Managers.achievements;
            if ((amR != null && amR.flags != null && amR.flags.Length > 7 && amR.flags[7]) || (Managers.enemies != null && Managers.enemies.finalWaveSpawned)) return 0;
            // a weak base comes first: no builders or too few archers -> the reserve must not block hammers/bows/recruits
            if (UnityEngine.Object.FindObjectsOfType<Worker>().Length < 2 || UnityEngine.Object.FindObjectsOfType<Archer>().Length < b.MinChargeArchers) return 0;
            if (LiveInnerPortals() == 1 && UnityEngine.Object.FindObjectsOfType<Archer>().Length >= b.FinalArchers - 6) return b.FinalBank + 4;   // bank for the final wave before the last charge
            Payable castle = null;
            foreach (var x in UnityEngine.Object.FindObjectsOfType<Payable>())
                if (x is PayableUpgrade && x.name.StartsWith("Castle") && CastleIndex(x.name) >= 4 && CastleIndex(x.name) <= 5) { castle = x; break; }
            if (castle != null) return CastleIndex(castle.name) == 4 ? (includeBank ? b.BankTarget() : 0) : Mathf.Min(b.PurseCap, castle.price + 2 * 6 + 4 * 4 + 3);   // castle 5 + 2 shields + 4 banners + purse
            int missing = Mathf.Max(0, (b._blitz ? 2 : b.BlitzKnights) - UnityEngine.Object.FindObjectsOfType<Knight>().Length - ShieldsWaiting());   // muster phase: shields for 4 knights are reserved (only 18 of 283 coins went to shields)
            int inner = 0; foreach (var po in AllPortals()) { var dm = po.GetComponent<Damageable>(); if (!po.outerSpawner && (dm == null || dm.hitPoints > 0)) inner++; }
            return Mathf.Min(b.PurseCap, missing * 6 + Mathf.Max(1, inner) * 4 + 3);   // shields for 2 knights + one banner per remaining portal + purse
        }       // castle 4 (8) + castle 5 (12) + 2 shields (12) + purse   // while saving for castle/shields the army only grows to this size (else nothing is ever saved)

        /// <summary>Farmhouse payable to build next (first farm once scythes are sold, second one from day 12), or null.</summary>
        /// <summary>User idea: one "main side" for farm and the first charges (both portals there first: that side becomes safe
        /// for the farm), the other side keeps its beggar camps for recruiting. Main side = fewer camps within 90 (tie: left).</summary>
        int MainSide()
        {
            if (_mainSide != 0) return _mainSide;
            float home = Managers.kingdom.campfirePosition; int l = 0, r = 0;
            foreach (var bc in UnityEngine.Object.FindObjectsOfType<BeggarCamp>()) { float d = bc.transform.position.x - home; if (Mathf.Abs(d) < 90f) { if (d < 0) l++; else r++; } }
            _mainSide = r < l ? 1 : -1;
            Plugin.Log("MAIN SIDE " + (_mainSide < 0 ? "left" : "right") + " (beggar camps L " + l + " / R " + r + ")");
            return _mainSide;
        }
        int _mainSide;

        /// <summary>Side of the next charges: the main side while it still has a living inner portal, then the other one.
        /// Shields are bought on that side so 2 knights stand together (user: shields were bought on both sides).</summary>
        int ChargeSide()
        {
            // the side whose nearest living inner portal is closest (run: 3 knights on the main side with portals 158/206 out,
            // the other side had one 90 out with a payable banner and no knight). Tie (within 20): main side.
            int ms = MainSide(); float home = Managers.kingdom.campfirePosition; float nl = 1e6f, nr = 1e6f;
            foreach (var po in AllPortals())
            {
                var dm = po.GetComponent<Damageable>();
                if (po.outerSpawner || (dm != null && dm.hitPoints <= 0)) continue;
                float d = po.transform.position.x - home;
                if (d < 0) nl = Mathf.Min(nl, -d); else nr = Mathf.Min(nr, d);
            }
            if (nl >= 1e6f && nr >= 1e6f) return ms;
            if (Mathf.Abs(nl - nr) < 20f) return ms;
            return nl < nr ? -1 : 1;
        }
        /// <summary>Shield shop on the charge side (falls back to any).</summary>
        Payable ShieldShop(Payable[] payables, float home, int maxPrice)
        {
            int cs = ChargeSide();
            var sh = Find(payables, x => x is PayableShield && SafeCanPay(x) && x.price <= maxPrice && (x.transform.position.x - home) * cs > 0, home);
            // each of the 4 shield shops (2 per side) supplies ONE knight -> max 2 knights per side (guide: "2 knights on both
            // sides"). Charge side first, then the other side (without the fallback the knights stopped at 2 with 36 coins).
            return sh ?? Find(payables, x => x is PayableShield && SafeCanPay(x) && x.price <= maxPrice, home);
        }

        Payable FarmTarget(Payable[] payables, float home)
        {
            bool scytheShop = false;
            foreach (var py in payables) if (py is PayableShop && py.name.Contains("Scythe")) scytheShop = true;
            if (!scytheShop) return null;
            int farmsBuilt = 0;
            foreach (var fh in UnityEngine.Object.FindObjectsOfType<Farmhouse>()) if (fh.level > 0 && Mathf.Abs(fh.transform.position.x - home) < 60f) farmsBuilt++;
            int farmers = UnityEngine.Object.FindObjectsOfType<Farmer>().Length;
            if (farmsBuilt > 0)
            {
                // guide: "upgrade all of your farms" - a level-1 farm linked ONE field (6 farmers, 1 working, day 13)
                return Find(payables, x => x is PayableUpgrade && x.name.StartsWith("Farmhouse") && !x.name.StartsWith("Farmhouse0") && SafeCanPay(x) && Mathf.Abs(x.transform.position.x - home) < 60f, home);
            }
            // only a farmhouse spot inside the walls or at most 20 in front of them (the wall then goes beyond the farm);
            // no forest clearing for a farm (that cost the army a lot in the first farm test)
            float lw = WallEdge(-1, home), rw = WallEdge(1, home);
            int ms = MainSide();
            var allPay = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Where(Resources.FindObjectsOfTypeAll<Payable>(), q => q.gameObject.scene.IsValid()));   // inactive trees/spots too: the cleared spot at -34 was never picked (inactive while the king was elsewhere)
            System.Func<Payable, bool> canPayAny = x => { bool r = false; try { r = x.CanPay(); } catch { } return r; };
            var farmMain = Find(allPay, x => x is PayableUpgrade && x.name.StartsWith("Farmhouse") && (canPayAny(x) || !x.isActiveAndEnabled) && (x.transform.position.x - home) * ms > 0 && Mathf.Abs(x.transform.position.x - home) < 45f, home);
            if (farmMain != null) return farmMain;
            var farm = Find(allPay, x => x is PayableUpgrade && x.name.StartsWith("Farmhouse") && (canPayAny(x) || !x.isActiveAndEnabled)
                                           && Mathf.Abs(x.transform.position.x - home) < 45f, home);   /* guide: farm close to the castle, then the wall beyond it (FarmWall) */   /* only inside the walls: a farm 20 in front stayed exposed (farm wall never built), max 1 farmer, no late income */
            // main side first: its farm at -34 ends up inside the walls (6 farmers by day 10); the off-side spot at 22
            // stays outside the wall (1-4 farmers, they die) - take it only after day 10
            // the main-side spot (-34) only becomes payable once the wall reaches it: earlier runs with a farm there had the
            // left wall at -41 first. Spot cleared (no trees) but not payable -> build the wall slot just beyond it.
            if (false)
            {
                Payable spotM = null; foreach (var fp in allPay) if (fp is PayableUpgrade && fp.name.StartsWith("Farmhouse0") && (fp.transform.position.x - home) * ms > 0 && Mathf.Abs(fp.transform.position.x - home) < 45f) spotM = fp;
                if (spotM != null)
                {
                    float sr = Mathf.Abs(spotM.transform.position.x - home), er = Mathf.Abs((ms < 0 ? lw : rw) - home);
                    Payable wb = null; float wd = float.MaxValue;
                    foreach (var w in allPay)
                    {
                        if (!(w is PayableUpgrade) || !w.name.StartsWith("Wall") || IsBuiltWall(w)) continue;
                        float wr = (w.transform.position.x - home) * ms;
                        if (wr <= er + 3f || wr < sr + 2f || wr > sr + 15f) continue;
                        if (wr < wd) { wd = wr; wb = w; }
                    }
                    if (wb != null) { if (_farmDiagDay != GameState.Day) { _farmDiagDay = GameState.Day; Plugin.Log("FARM TARGET d" + GameState.Day + ": spot " + spotM.transform.position.x.ToString("0") + " needs the wall first -> " + wb.name + "@" + wb.transform.position.x.ToString("0")); } return wb; }
                }
            }
            if (farm != null) return farm;   /* main-side-first (day < 11) reverted: the -34 spot is not buildable before the wall reaches -41 */
            if (!FarmClearTrees) return farm;
            // farmhouse spots only become payable inside the buildable (cleared) land: cut the trees between the camp
            // and the nearest spot, fewest trees first
            Payable bestTree = null; int bestCount = 99;
            foreach (var fp in allPay)
            {
                if (!(fp is PayableUpgrade) || !fp.name.StartsWith("Farmhouse")) continue;
                float fx = fp.transform.position.x;
                if (fx < lw - 20f || fx > rw + 20f) continue;   // only spots right in front of the walls
                if (false && (fx - home) * ms < 0) continue;   // main side first (right spot 22 got cleared on day 8, farm outside the wall again)
                float lo = Mathf.Min(home, fx) - 2f, hi = Mathf.Max(home, fx) + 2f;
                int count = 0; Payable nearest = null; float nd = float.MaxValue;
                foreach (var t in allPay)
                {
                    if (!t.name.StartsWith("Tree")) continue;
                    float tx = t.transform.position.x;
                    if (tx < lo || tx > hi) continue;
                    count++;
                    bool tcp = false; try { tcp = t.CanPay(); } catch { }   /* SafeCanPay needs isActiveAndEnabled: trees 30+ out are inactive, clearing stopped on day 7 */
                    if (tcp && !OnCooldown(t.GetInstanceID()) && Mathf.Abs(tx - home) < nd) { nd = Mathf.Abs(tx - home); nearest = t; }
                }
                if (nearest != null && count <= 4 && count < bestCount) { bestCount = count; bestTree = nearest; }   // a few trees at most
            }
            if (_farmDiagDay != GameState.Day) { _farmDiagDay = GameState.Day; var sb = new System.Text.StringBuilder("FARM TARGET d" + GameState.Day + " ms " + ms + " lw " + lw.ToString("0") + " rw " + rw.ToString("0") + ":");
                foreach (var fp in allPay) { if (!(fp is PayableUpgrade) || !fp.name.StartsWith("Farmhouse")) continue; float fx = fp.transform.position.x; int c = 0, cp = 0, cd = 0; float lo = Mathf.Min(home, fx) - 2f, hi = Mathf.Max(home, fx) + 2f;
                    foreach (var t in allPay) { if (!t.name.StartsWith("Tree")) continue; float tx = t.transform.position.x; if (tx < lo || tx > hi) continue; c++; bool q = false; try { q = t.CanPay(); } catch { } if (q) cp++; if (OnCooldown(t.GetInstanceID())) cd++; }
                    sb.Append(" [" + fp.name.Replace("(Clone)", "") + "@" + fx.ToString("0") + " trees " + c + " payable " + cp + " cooldown " + cd + "]"); }
                sb.Append(" -> " + (bestTree != null ? "tree@" + bestTree.transform.position.x.ToString("0") : "none")); Plugin.Log(sb.ToString()); }
            _farmTree = bestTree;   // farm side: its last tree may stand next to a camp (run: tree on a 600 s camp cooldown, no farm all game)
            return bestTree;
        }

        /// <summary>Shields lying at a shield shop (bought, not yet taken by a peasant).</summary>
        static int ShieldsWaiting()
        {
            int n = 0;
            var shops = UnityEngine.Object.FindObjectsOfType<PayableShield>();
            foreach (var ds in UnityEngine.Object.FindObjectsOfType<DroppableShield>())
            {
                if (ds == null || ds.GetComponentInParent<Character>() != null) continue;
                // only shields at a shield shop count: one dropped by a dead knight far outside blocked bow purchases forever
                bool atShop = false;
                foreach (var sh in shops) if (Mathf.Abs(sh.transform.position.x - ds.transform.position.x) < 10f) atShop = true;
                if (atShop) n++;
            }
            return n;
        }

        /// <summary>
        /// Next assault purchase not affordable yet -> save for it (army growth still continues). Order: castle up to
        /// level 5 (shield shops), then shields until KnightTarget knights exist.
        /// </summary>
        bool AssaultSaving(Payable[] payables, int day, float hour, float home, float px)
        {
            var k = Managers.kingdom;
            if (!k.isDaytime || hour > k.dayEnd - 4f) return false;
            int coins = GameState.Coins;
            // a bought shield is a tool: only a peasant can take it (and becomes a knight). Without idle peasants it
            // just lies at the shop -> recruit a beggar for it.
            if (ShieldsWaiting() > 0)
            {
                int peasantsNow = UnityEngine.Object.FindObjectsOfType<Peasant>().Length;
                if (peasantsNow < ShieldsWaiting() && coins >= 4 && hour < k.dayEnd - 5f)
                {
                    var b = NearestBeggar(px, home - 150f, home + 150f);
                    if (b != null) { Cool(b.GetInstanceID(), 10f); Status = "Assault: recruit a peasant for the shield"; Recruit(b); return true; }
                }
            }
            // a ready knight goes first: saving for the next shield (but after recruiting for waiting shields) must not block the morning charge
            if (hour >= 7f && hour < k.dayEnd - 7f) foreach (var kn in UnityEngine.Object.FindObjectsOfType<Knight>()) { try { if ((bool)Acc.Call(kn, "CanCharge")) return false; } catch { } }
            Payable item = null; string what = null;
            var castle = Find(payables, x => x is PayableUpgrade && x.name.StartsWith("Castle") && SafeCanPay(x) && CastleIndex(x.name) <= 5);
            int target = 0;
            if (castle != null)
            {
                item = castle; what = "castle " + castle.name.Replace("(Clone)", "");
                target = CastleIndex(castle.name) == 4 ? BankTarget() : castle.price + 3;
                if (CastleIndex(castle.name) == 4) what = "castle 4+5 and shields";
            }
            else if (UnityEngine.Object.FindObjectsOfType<Knight>().Length + ShieldsWaiting() < 4)   /* guide: 2 knights on both sides by day 15 */   // with 2 knights the charges come first; more shields only from spare coins
            {
                var sh = ShieldShop(payables, home, 999);
                if (sh != null) { item = sh; what = "shield"; }
            }
            if (target == 0 && item != null) target = item.price + 3;
            if (item == null || coins >= target) return false;     // nothing to save for / affordable: AssaultStep buys it
            // keep the army growing while saving (same as the wall schedule)
            int archersNow = UnityEngine.Object.FindObjectsOfType<Archer>().Length;
            var payablesAll = payables;
            if (archersNow < PreCastleArcherCap(Mathf.Min(2 * day + 4, AssaultArmyCap)) && hour < k.dayEnd - 5f)
            {
                int peasants = UnityEngine.Object.FindObjectsOfType<Peasant>().Length, onDisplay = 0; PayableShop bow = null;
                foreach (var py in payablesAll) { var shp = py as PayableShop; if (shp == null) continue; onDisplay += shp.GetItemCount(); if (shp.name.Contains("Bow")) bow = shp; }
                { var scf = ScytheFirst(payablesAll, home); if (scf != null && peasants > onDisplay + ShieldsWaiting() && coins >= scf.price && Affordable(scf.price)) { Status = "Army while saving: buy scythe (farm)"; PayAt(scf); return true; } }
                if (peasants > onDisplay + ShieldsWaiting() && bow != null && SafeCanPay(bow) && coins >= bow.price && Affordable(bow.price)) { Status = "Army while saving: buy bow"; PayAt(bow); return true; }
                if (peasants < onDisplay + 2 && peasants < 4 && coins >= 4)
                {
                    var b = NearestBeggar(px, home - 150f, home + 150f);
                    if (b != null) { Cool(b.GetInstanceID(), 10f); Status = "Army while saving: recruit"; Recruit(b); return true; }
                }
            }
            if (CollectOutside("Saving for " + what, home, px)) return true;
            var c = NearestCoin(px, home - 40f, home + 40f);
            if (c != null) { Cool(c.GetInstanceID(), 30f); Status = "Saving for " + what + ": coin"; Push("goto " + F(c.transform.position.x) + " 0.3 15"); return true; }
            Status = "Saving for " + what + " (" + coins + "/" + target + ")";
            float l = WallEdge(-1, home), r = WallEdge(1, home);
            Push("walkto " + F(px < home ? r - 1f : l + 1f) + " 1 20");
            return true;
        }

        /// <summary>Game code: Won = final wave spawned AND no enemy isAttacking anymore. Run with all portals down on day 25 still
        /// fought on day 31 (1167 kills). Log who is still attacking, every game hour.</summary>
        void FinalWaveDiag()
        {
            if (Managers.enemies == null || !Managers.enemies.finalWaveSpawned || Time.time < _fwDiagAt) return;
            _fwDiagAt = Time.time + 10f;
            var types = new System.Collections.Generic.Dictionary<string, int>(); int att = 0, all = 0; float minX = 1e6f, maxX = -1e6f;
            foreach (var e in UnityEngine.Object.FindObjectsOfType<Enemy>())
            {
                all++; bool a = false; try { a = (bool)Acc.Call(e, "get_isAttacking"); } catch { }
                if (!a) continue; att++;
                string n = e.name.Replace("(Clone)", ""); int c; types.TryGetValue(n, out c); types[n] = c + 1;
                minX = Mathf.Min(minX, e.transform.position.x); maxX = Mathf.Max(maxX, e.transform.position.x);
            }
            var sb = new System.Text.StringBuilder(); foreach (var kv in types) sb.Append(" " + kv.Key + "x" + kv.Value);
            int outer = 0; foreach (var po in AllPortals()) if (po.outerSpawner) outer++;
            Plugin.Log("FINAL WAVE d" + GameState.Day + " h" + GameState.Hour.ToString("0.0") + (Managers.kingdom.isDaytime ? " day" : " night") + ": attacking " + att + "/" + all + " x" + minX.ToString("0") + ".." + maxX.ToString("0") + " outerPortals " + outer + " |" + sb);
        }
        float _fwDiagAt, _mornHbAt;

        /// <summary>Same rule as the payid crown guard: from day 10 a purchase must leave 6 coins (else it is skipped at the shop).</summary>
        public static bool Affordable(int price) { int guard = GameState.Day >= 10 ? (GameState.Hour < 15f && Managers.kingdom.isDaytime ? 4 : 6) : 0; /* morning/midday 2: guard 6 with 6-7 coins froze the economy (farm without farmers, idle peasants, days 16-21) */ if (HordeSide() != 0) guard = 10; if (GameState.Day >= 5 && BossWaveOn(GameState.Day) && GameState.Hour >= 12f) guard = 10; return GameState.Coins - price >= guard; }   // boss night: several hits - keep 10
        static bool KnightReady()
        {
            foreach (var kn in UnityEngine.Object.FindObjectsOfType<Knight>()) { try { if ((bool)Acc.Call(kn, "CanCharge")) return true; } catch { } }
            return false;
        }

        /// <summary>Wave schedule (Director events): is a boss wave scheduled for the given day? Cycles are N regular days ->
        /// boss day -> recovery day. Charges on a boss day cost the escorts that the boss night needs at home.</summary>
        static bool BossWaveOn(int day)
        {
            try
            {
                var evs = Acc.Get<object>(Managers.director, "_events") as System.Collections.IList; if (evs == null) return false;
                foreach (var ev in evs)
                {
                    if (ev == null) continue; object wv = null; try { wv = ev.GetType().GetProperty("wave", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic).GetValue(ev, null); } catch { }
                    var wo = wv as UnityEngine.Object; if (wo == null || !wo.name.Contains("Boss")) continue;
                    int sd = -1; try { sd = (int)ev.GetType().GetField("startDay", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic).GetValue(ev); } catch { }
                    if (sd == day) return true;
                }
            } catch { }
            return false;
        }

        /// <summary>User decision: from castle 5 until 4 knights (and before the blitz) the coins go into shields - walls are only
        /// kept at level 2 (wrecks are rebuilt), no towers (runs had 1-2 knights by day 17 while towers/walls ate the coins).</summary>
        public static bool MusterPhase()
        {
            var b = Plugin.Instance != null ? Plugin.Instance.Brain : null;
            if (b == null || b.Mode != "master" || b._blitz || CastleLevelNow() < 5) return false;
            return UnityEngine.Object.FindObjectsOfType<Knight>().Length + ShieldsWaiting() < b.BlitzKnights;
        }

        /// <summary>Guide: "beware of the horde after a portal's closing" - a destroyed portal still spawns its queue (48 in one run),
        /// which hit the wall the next afternoon while the king collected on the other side (crown lost day 18).
        /// Returns the side (-1/1) of a dead inner portal with a pending queue, 0 if none.</summary>
        static int _hordeSkipLog = -1;
        int _breachSide = 0; float _breachUntil = 0f;
        public static int HordeSide()
        {
            try
            {
                float home = Managers.kingdom.campfirePosition;
                foreach (var po in Resources.FindObjectsOfTypeAll<Portal>())   /* far portals are inactive: FindObjectsOfType missed the horde (tour left, crown lost d20) */
                {
                    var dm = po.GetComponent<Damageable>();
                    if (!po.gameObject.scene.IsValid()) continue; if (po.outerSpawner || dm == null || dm.hitPoints > 0) continue;
                    var q = Acc.Get<object>(po, "_spawnQueue") as System.Collections.ICollection;
                    if (q != null && q.Count > 0) return po.transform.position.x < home ? -1 : 1;
                }
            } catch { }
            return 0;
        }

        /// <summary>Purse near the bag limit (~39-43 spills, half into the water): spend on what the assault needs anyway -
        /// castle upgrades first (castle 5 is the bottleneck), then wall upgrades, then towers. Day 3 sat at 37-43 coins all day.</summary>
        bool OverflowSpend()
        {
            int coins = GameState.Coins;
            if (coins < PurseCap + 2 || OnCooldown(777500)) return false;
            var k = Managers.kingdom; if (!k.isDaytime || GameState.Hour > k.dayEnd - 2f) return false;
            float home = k.campfirePosition, px = GameState.PX;
            var payables = UnityEngine.Object.FindObjectsOfType<Payable>();
            Payable pick = null; string what = "castle";
            // blitz needs shields: spending d3-20 was 283 coins, only 18 on shields (towers 21, purse-full towers/castle 39)
            if (CastleLevelNow() >= 5 && UnityEngine.Object.FindObjectsOfType<Knight>().Length + ShieldsWaiting() < KnightTarget) { pick = ShieldShop(payables, home, coins - 12); what = "shield"; }
            if (pick == null) { pick = Find(payables, x => x is PayableUpgrade && x.name.StartsWith("Castle") && !x.name.StartsWith("Castle0") && SafeCanPay(x) && x.price <= coins - 12, home); what = "castle"; }
            // no wall upgrades here: Wall3 (price 9) drained 25 coins at the outer wall on day 22 and left the king broke at night
            if (pick == null && !MusterPhase() && UseTowers) { pick = Find(payables, x => x is PayableUpgrade && x.name.StartsWith("Tower") && SafeCanPay(x) && x.price <= coins - 12 && Mathf.Abs(x.transform.position.x - home) < Mathf.Abs(WallEdge(x.transform.position.x < home ? -1 : 1, home) - home) - 2f, home); what = "tower"; }
            if (pick == null) { pick = ShieldShop(payables, home, coins - 12); what = "shield"; }
            // no statues here: the trip to a statue 89 out cost 20 coins in enemy hits before paying (day 21)
            if (pick == null) { Cool(777500, 20f); return false; }
            Status = "Purse full (" + coins + "): " + what + " " + pick.name.Replace("(Clone)", "") + " (" + pick.price + ")"; Plugin.Log(Status + " d" + GameState.Day);
            PayAt(pick); return true;
        }

        /// <summary>User: "can tools and knights be bought at night?" - the shops stand at the camp inside the walls and the king only
        /// waited at the fire. Shields (up to 4 knights), scythes (farm), bows - only for a peasant who can pick it up, 12-coin guard.</summary>
        bool NightShop()
        {
            var k = Managers.kingdom; bool night = !k.isDaytime || GameState.Hour >= k.dayEnd - 1f;
            if (!night || GameState.Day < 3 || OnCooldown(777600)) return false;
            float home = k.campfirePosition, px = GameState.PX;
            var en = NearestEnemy(px); if (en != null && Mathf.Abs(en.transform.position.x - home) < 25f) return false;
            int coins = GameState.Coins;
            var payables = UnityEngine.Object.FindObjectsOfType<Payable>();
            int peasants = UnityEngine.Object.FindObjectsOfType<Peasant>().Length, onDisplay = 0; PayableShop bow = null;
            foreach (var py in payables) { var sh = py as PayableShop; if (sh == null) continue; onDisplay += sh.GetItemCount(); if (sh.name.Contains("Bow")) bow = sh; }
            bool idle = peasants > onDisplay + ShieldsWaiting();   // shields/scythes/bows need an idle peasant, upgrades do not
            float l = WallEdge(-1, home), r = WallEdge(1, home);
            Payable pick = null; string what = null;
            if (idle && UnityEngine.Object.FindObjectsOfType<Knight>().Length + ShieldsWaiting() < 4)
            { pick = ShieldShop(payables, home, coins - 12); what = "shield"; }
            if (pick == null && idle) { var sc = ScytheFirst(payables, home); if (sc != null && sc.price <= coins - 12) { pick = sc; what = "scythe"; } }
            if (pick == null && idle && bow != null && SafeCanPay(bow) && bow.price <= coins - 12 && UnityEngine.Object.FindObjectsOfType<Archer>().Length < PreCastleArcherCap(30)) { pick = bow; what = "bow"; }
            // user: use the night better - castle and farm upgrades stand inside the walls (no peasant needed)
            if (pick == null) { pick = Find(payables, x => x is PayableUpgrade && x.name.StartsWith("Castle") && !x.name.StartsWith("Castle0") && SafeCanPay(x) && x.price <= coins - 12, home); what = "castle"; }
            if (pick == null) { pick = Find(payables, x => x is PayableUpgrade && x.name.StartsWith("Farmhouse") && !x.name.StartsWith("Farmhouse0") && SafeCanPay(x) && x.price <= coins - 12 && x.transform.position.x > l + 2f && x.transform.position.x < r - 2f, home); what = "farm upgrade"; }
            if (pick == null) { Cool(777600, 10f); return false; }
            Cool(777600, 3f);
            Status = "Night: buy " + what + " (" + pick.price + ")"; Plugin.Log(Status + " d" + GameState.Day);
            PayAt(pick); return true;
        }

        /// <summary>User idea: one daily round - far right, far left, home - doing everything on the way (recruit in passing,
        /// taxes from archers/farmers, coins nearby) instead of riding back and forth for every single job. Bows are bought at night.</summary>
        bool TourStep()
        {
            var k = Managers.kingdom; int day = GameState.Day; float hour = GameState.Hour, px = GameState.PX, home = k.campfirePosition;
            if (_tourDay != day) { _tourDay = day; _tourLeg = 0; _tourLegStart = -1f; }
            if (_tourLegStart < 0f) _tourLegStart = hour;
            if (hour - _tourLegStart > 4f) { _tourLeg++; _tourLegStart = hour; Plugin.Log("Tour leg skipped (blocked) d" + day); }
            if (HordeSide() != 0) return false;   // horde after a portal kill: no tour
            if (_tourLeg >= 3 || day < 3 || !k.isDaytime || hour < 7f || hour > k.dayEnd - 4f) return false;
            if (Managers.techUpgrades != null && !Managers.techUpgrades.stoneBuilding && day >= 4 && hour < k.dayEnd - 9f) { var ms = MasonShrine(k.campfirePosition); if (ms != null && GameState.Coins >= ms.price + 4) return false; }   /* run d4: 24 coins, shrine 11 - the tour won every morning, shrine trip never started */
            if (BigEnemyNear(px, 40f)) return false;
            if (_tourLeg < 2)
            {
                int side = _tourLeg == 0 ? 1 : -1;
                float edge = WallEdge(side, home), far = edge + side * 20f;
                foreach (var bg in UnityEngine.Object.FindObjectsOfType<Beggar>()) { float bx = bg.transform.position.x; if ((bx - home) * side > 0 && Mathf.Abs(bx - home) < 90f && (bx - far) * side > 0) far = bx + side * 3f; }
                foreach (var fm in UnityEngine.Object.FindObjectsOfType<Farmer>()) { float fx = fm.transform.position.x; if ((fx - home) * side > 0 && Mathf.Abs(fx - home) < 90f && (fx - far) * side > 0) far = fx + side * 3f; }
                foreach (var po in AllPortals()) { float ppx = po.transform.position.x; if ((ppx - home) * side > 0 && (far - (ppx - side * 35f)) * side > 0) far = ppx - side * 35f; }
                if (Mathf.Abs(far - home) > 90f) far = home + side * 90f;
                if ((far - px) * side <= 2f) { _tourLeg++; _tourLegStart = hour; return TourStep(); }
                Status = "Tour " + (side > 0 ? "right" : "left") + " to x" + far.ToString("0");
                Push("goto " + F(far) + " 1.5 " + F(10f + Mathf.Abs(far - px) * 0.5f));
                return true;
            }
            if (Mathf.Abs(px - home) <= 4f) { _tourLeg = 3; return false; }
            Status = "Tour: home"; Push("goto " + F(home) + " 2 " + F(10f + Mathf.Abs(home - px) * 0.5f));
            return true;
        }
        int _tourDay = -1, _tourLeg; float _tourLegStart = -1f;

        /// <summary>Idle recruits first get a bow (2 coins = 1 archer): after a charge 4-12 peasants stood idle for days while the
        /// coins went into knight armour, scythes and walls (army stuck at 12-14 archers, defence collapsed on day 23).</summary>
        bool IdleBows()
        {
            if (OnCooldown(777700)) return false;
            var k = Managers.kingdom; float home = k.campfirePosition, px = GameState.PX;
            var en = NearestEnemy(px); if (en != null && Mathf.Abs(en.transform.position.x - home) < 20f) return false;
            var payables = UnityEngine.Object.FindObjectsOfType<Payable>();
            int peasants = UnityEngine.Object.FindObjectsOfType<Peasant>().Length, onDisplay = 0; PayableShop bow = null, ham = null;
            foreach (var py in payables) { var sh = py as PayableShop; if (sh == null) continue; onDisplay += sh.GetItemCount(); if (sh.name.Contains("Bow")) bow = sh; else if (sh.name.Contains("Hammer")) ham = sh; }
            int archers = UnityEngine.Object.FindObjectsOfType<Archer>().Length;
            // scythes before bows once a farm stands (run: farm without farmers, income 1-3/day, no coins for banners)
            {
                PayableShop sc = null; foreach (var py in payables) { var sh = py as PayableShop; if (sh != null && sh.name.Contains("Scythe")) sc = sh; }
                bool farm = false; foreach (var fh in UnityEngine.Object.FindObjectsOfType<Farmhouse>()) if (fh.level > 0) farm = true;
                if (sc != null && farm && !FarmsExposed(k.campfirePosition) && UnityEngine.Object.FindObjectsOfType<Farmer>().Length < FarmerTarget && peasants > onDisplay + ShieldsWaiting() && SafeCanPay(sc) && Affordable(sc.price))
                { Cool(777700, 2f); Status = "Idle recruits: buy scythe (farm)"; PayAt(sc); return true; }
            }
            // builders first: workers died (4 -> 0) and no forward wall towards the far portals got built for 6 days
            if (ham != null && UnityEngine.Object.FindObjectsOfType<Worker>().Length < 3 && peasants > onDisplay + ShieldsWaiting() && SafeCanPay(ham) && Affordable(ham.price))
            { Cool(777700, 2f); Status = "Idle recruits: buy hammer (workers low)"; PayAt(ham); return true; }
            if (bow == null || peasants <= onDisplay + ShieldsWaiting() + 1 || archers >= PreCastleArcherCap(AssaultArmyCap) || !SafeCanPay(bow) || !Affordable(bow.price)) { Cool(777700, 8f); return false; }
            Cool(777700, 2f);
            Status = "Idle recruits: buy bow (" + peasants + " idle)"; PayAt(bow); return true;
        }

        /// <summary>User suggestion: towers inside the walls can be paid at night (the king only waited at the fire), which frees
        /// the day for collecting. Same tower targets as by day; the castle/shield reserve is never touched.</summary>
        bool NightTowers()
        {
            var k = Managers.kingdom; int day = GameState.Day;
            bool night = !k.isDaytime || GameState.Hour >= k.dayEnd - 1f;
            if (!night || day < 9 || OnCooldown(777400) || !UseTowers) return false;
            if (CastleLevelNow() >= 5 && UnityEngine.Object.FindObjectsOfType<Knight>().Length + ShieldsWaiting() < 4) return false;   // shields first (blitz)
            float px = GameState.PX, home = k.campfirePosition;
            var en = NearestEnemy(px); if (en != null && Mathf.Abs(en.transform.position.x - home) < 25f) return false;
            int budget = Mathf.Min(GameState.Coins - AssaultReserve(true) - 4, GameState.Coins - 12);   // keep a crown guard for the dawn (night tower + morning trip left 7 coins: crown lost day 21)
            int ttarget = day >= 20 ? 3 : day >= 14 ? 2 : 1;
            float l = WallEdge(-1, home), r = WallEdge(1, home);
            Payable best = null; int bestLvl = 99;
            foreach (var p in UnityEngine.Object.FindObjectsOfType<Payable>())
            {
                if (!(p is PayableUpgrade) || !p.name.StartsWith("Tower") || OnCooldown(p.GetInstanceID()) || p.price > budget) continue;
                float x = p.transform.position.x; if (x <= l + 3f || x >= r - 3f) continue;
                int lvl = TowerLevelOf(p); if (lvl >= ttarget || lvl >= bestLvl) continue;
                bool payable = false; try { payable = p.CanPay(); } catch { } if (!payable) continue;   // far payables are inactive at night: CanPay without the isActiveAndEnabled check
                best = p; bestLvl = lvl;
            }
            if (best == null) { Cool(777400, 20f); return false; }
            Cool(best.GetInstanceID(), 30f);
            Status = "Night: tower L" + bestLvl + "->" + (bestLvl + 1) + " (" + best.price + ")"; Plugin.Log(Status + " d" + day);
            Push("goto " + F(PayX(best)) + " 0.3 40"); Push("payid " + best.GetInstanceID() + " " + F(PayX(best))); Push("goto " + F(home) + " 1 40");
            return true;
        }

        /// <summary>A boss/ogre/squid within the given range (day 18: sweeping a coin towards a boss inside the walls cost the last 8 coins).</summary>
        static bool BigEnemyNear(float x, float range)
        {
            foreach (var e in UnityEngine.Object.FindObjectsOfType<Enemy>())
            {
                if (!IsLiveEnemy(e) || Mathf.Abs(e.transform.position.x - x) > range) continue;
                if (e.GetComponent<Boss>() != null || e.GetComponent<Ogre>() != null || e.GetComponent<Squid>() != null) return true;
            }
            return false;
        }

        /// <summary>User observation: riding home through the archers, their tax coins land behind the galloping king and stay there.
        /// Any coin within 12 units is picked up first (at night only inside the walls).</summary>
        bool SweepNearCoins()
        {
            if (GameState.Coins >= PurseCap + 3) return false;
            var k = Managers.kingdom; float px = GameState.PX, home = k.campfirePosition;
            if (BigEnemyNear(px, 30f)) return false;
            float l = WallEdge(-1, home), r = WallEdge(1, home);
            bool night = !k.isDaytime || GameState.Hour >= k.dayEnd - 0.5f;
            var en = NearestEnemy(px); if (en != null && Mathf.Abs(en.transform.position.x - px) < 15f && !WallBetween(px, en.transform.position.x)) return false;
            Coin best = null; float bd = 12f;
            foreach (var c in UnityEngine.Object.FindObjectsOfType<Coin>())
            {
                if (c.pickedUp || OnCooldown(c.GetInstanceID()) || c.transform.position.y < -3f) continue;
                if (c.droppedByPlayer && Time.time - _lastTap < 15f) continue;   // payments/recruit coins
                float x = c.transform.position.x, d = Mathf.Abs(x - px);
                if (night && (x <= l || x >= r)) continue;
                if (BigEnemyNear(x, 20f)) continue;
                if (d < bd) { bd = d; best = c; }
            }
            if (best == null) return false;
            Cool(best.GetInstanceID(), 15f);
            Status = "Sweep: coin " + bd.ToString("0") + " away"; Push("walkto " + F(best.transform.position.x) + " 0.3 8");
            return true;
        }

        /// <summary>User observation "the horse never eats grass". Game code: standing still on grass for eatDelay makes the horse eat;
        /// while well fed (wellFedDuration) galloping costs no stamina. The bot never stood still on grass.</summary>
        bool Graze()
        {
            var k = Managers.kingdom; var pl = GameState.Player;
            Steed steed = pl != null ? Acc.Get<Steed>(pl, "_steed") : null;
            if (pl == null || steed == null || !k.isDaytime || GameState.Hour > k.dayEnd - 3f || OnCooldown(777300)) return false;
            if (Acc.Get<float>(pl, "_wellFedTimer") > 0f) return false;   // measured: 2 s on grass = 48 s gallop without stamina cost - always worth it
            float px = GameState.PX;
            var en = NearestEnemy(px); if (en != null && Mathf.Abs(en.transform.position.x - px) < 30f) return false;
            Cool(777300, 25f);
            float wait = Acc.Get<float>(steed, "eatDelay") + Acc.Get<float>(steed, "eatDuration") + 0.5f;
            if (Acc.GetInt(pl, "_groundType") == 1) { Status = "Horse: graze here"; Push("wait " + F(wait)); return true; }
            Grass best = null; float bd = 10f;
            foreach (var g in UnityEngine.Object.FindObjectsOfType<Grass>()) { float d = Mathf.Abs(g.transform.position.x - px); if (d < bd) { bd = d; best = g; } }
            if (best == null) return false;
            Status = "Horse: graze (grass " + bd.ToString("0") + " away)"; Push("walkto " + F(best.transform.position.x) + " 0.5 8"); Push("wait " + F(wait));
            return true;
        }

        /// <summary>User observation "farm without farmers": scythes were only bought for idle peasants, but every recruit got a bow
        /// at once. With a built farm and fewer than 4 farmers the next recruit gets a scythe instead of a bow.</summary>
        PayableShop ScytheFirst(Payable[] payables, float home)
        {
            int farms = 0; foreach (var fh in UnityEngine.Object.FindObjectsOfType<Farmhouse>()) if (fh.level > 0 && Mathf.Abs(fh.transform.position.x - home) < 60f) farms++;
            if (farms == 0) return null;
            PayableShop sc = null; int scDisp = 0;
            foreach (var py in payables) { var sh = py as PayableShop; if (sh != null && sh.name.Contains("Scythe")) { sc = sh; scDisp = sh.GetItemCount(); } }
            int farmers = UnityEngine.Object.FindObjectsOfType<Farmer>().Length;
            if (sc == null || farmers + scDisp >= Mathf.Min(FarmerTarget, 6 * farms) || !SafeCanPay(sc)) return null;
            if (Time.time >= _farmDiagAt) { _farmDiagAt = Time.time + 60f; Plugin.Log("FARM DIAG farms " + farms + " farmers " + farmers + " exposed " + FarmsExposed(home) + " -> scythe first"); }
            return sc;
        }
        float _farmDiagAt, _grazeErrAt; int _chargeLateLog, _chargeSkipLog, _fwDiagDay, _fwGateDay;

        /// <summary>User observation: by day the archers hunt OUTSIDE the walls and carry the coins - they hand them over only when
        /// the king passes by. Saving used to patrol inside the walls only. Ride out to them (and pick up coins out there) when it is safe.</summary>
        bool CollectOutside(string label, float home, float px)
        {
            if (HordeSide() != 0) return false;   // horde pending: stay inside
            if (GameState.Coins >= PurseCap + 3) return false;
            var k = Managers.kingdom;
            if (!k.isDaytime || GameState.Hour > k.dayEnd - 3f) return false;
            float l = WallEdge(-1, home), r = WallEdge(1, home);
            var en = NearestEnemy(px); if (en != null && Mathf.Abs(en.transform.position.x - px) < 30f) return false;
            if (BigEnemyNear(px, 60f)) return false;
            var portals = AllPortals();
            System.Func<float, bool> safeX = x => { foreach (var po in portals) if (Mathf.Abs(po.transform.position.x - x) < 30f) return false; return Mathf.Abs(x - home) < 120f; };
            // coins lying outside the walls (dropped by hunted animals)
            Coin best = null; float bd = 1e6f;
            foreach (var c in UnityEngine.Object.FindObjectsOfType<Coin>())
            {
                float x = c.transform.position.x;
                if (c.pickedUp || c.droppedByPlayer || OnCooldown(c.GetInstanceID()) || (x > l && x < r) || c.transform.position.y < -3f || !safeX(x)) continue;
                float d = Mathf.Abs(x - px); if (d < bd) { bd = d; best = c; }
            }
            if (best != null && bd < 60f) { Cool(best.GetInstanceID(), 30f); Status = label + ": coin outside"; Push("goto " + F(best.transform.position.x) + " 0.3 " + F(10f + bd * 0.5f)); return true; }
            if (OnCooldown(777200)) return false;
            Component pick = null; float pd = 0f;
            foreach (var ar in UnityEngine.Object.FindObjectsOfType<Archer>())
            {
                float ax = ar.transform.position.x, d = Mathf.Abs(ax - px);
                if ((ax > l - 2f && ax < r + 2f) || d < 6f || OnCooldown(ar.GetInstanceID()) || !safeX(ax)) continue;
                if (d > pd) { pd = d; pick = ar; }
            }
            // farmers pay their harvest as taxes too - only when the king rides past (user: "does the king fetch the farm money?")
            if (!OnCooldown(777210)) foreach (var fm in UnityEngine.Object.FindObjectsOfType<Farmer>())   // alternate: after a farm visit the archers outside get ~4 game hours (user: farmers only)
            {
                float fx = fm.transform.position.x, d = Mathf.Abs(fx - px);
                if (d < 6f || OnCooldown(fm.GetInstanceID()) || !safeX(fx)) continue;
                if (d + 30f > pd) { pd = d + 30f; pick = fm; }   // farmers first: the farm is the steady income
            }
            if (pick == null) return false;
            Cool(pick.GetInstanceID(), 60f); Cool(777200, 4f); pd = Mathf.Abs(pick.transform.position.x - px);
            if (pick is Farmer) Cool(777210, 40f);
            Status = label + (pick is Farmer ? ": collect from farmers" : ": collect from archers outside");
            Push("goto " + F(pick.transform.position.x) + " 1 " + F(10f + pd * 0.5f)); Push("wait 1");
            return true;
        }

        /// <summary>Portal assault (master mode): returns true if it queued an action.</summary>
        bool AssaultStep(Payable[] payables, int day, float hour, int budget, int archers, float home, float px)
        {
            if ((Mode != "master" && Mode != "survive") || day < 5) return false;
            bool assault = Mode == "master";
            var k = Managers.kingdom; var am = Managers.achievements;
            bool finalWave = Managers.enemies != null && Managers.enemies.finalWaveSpawned;
            bool morning = k.isDaytime && hour < k.dayEnd - 9f;
            bool wallsOk = WallsOnSide(-1, home) > 0 && WallsOnSide(1, home) > 0;
            // armour first: knights at home with < 3 coins die at the portal (runs: 1-coin knights died 3x at 122 / 162).
            // The arm step at the end of this method was reached only on 4 of ~40 days (earlier steps return first).
            if (assault && k.isDaytime && hour < k.dayEnd - 2f && Time.time - _chargePaidAt > 24f * 10f && budget >= 7)
            {
                foreach (var kn in UnityEngine.Object.FindObjectsOfType<Knight>())
                {
                    int kc = 99; try { kc = Acc.Wallet(kn).coins; } catch { }
                    float kx = kn.transform.position.x;
                    if (kc >= 4 || Mathf.Abs(kx - home) > 55f || OnCooldown(kn.GetInstanceID())) continue;
                    Cool(kn.GetInstanceID(), 6f);
                    Status = "Assault: arm knight early (" + kc + "/4 coins)";
                    Push("walkto " + F(kx) + " 0.6 20"); Push("tap 2"); Push("wait 1.5"); return true;
                }
            }

            // farm first (wall schedule saves for it), then the castle
            if (UseFarms && day >= 5 && day < 18 && (UnityEngine.Object.FindObjectsOfType<Knight>().Length == 0 || day >= 10) && UnityEngine.Object.FindObjectsOfType<Archer>().Length >= 10 && FarmTarget(payables, home) != null) return false;
            // castle first from day 8 (level 5 = shield shops) - only when attacking; survive upgrades normally
            if (assault && day >= (TenthRush ? 4 : 8) && archers >= 6)
            {
                var castle = Find(payables, x => x is PayableUpgrade && x.name.StartsWith("Castle") && SafeCanPay(x) && CastleAllowed(x.name));
                if (castle != null && k.isDaytime && hour < k.dayEnd - 5f && budget >= castle.price + 3) { Status = "Assault prep: castle " + castle.name.Replace("(Clone)", "") + " (" + castle.price + ")"; PayAt(castle); return true; }
            }
            // statues (guide): archer statue buffs all archers, worker statue buffs the walls; a charge lasts some days,
            // 5-6 coins per level. Archer statue before charges, worker statue for the final assault phase.
            if (assault && morning && hour >= 7f && archers >= MinChargeArchers && !_armyFirst && (UnityEngine.Object.FindObjectsOfType<Knight>().Length > 0 || (am != null && am.flags != null && am.flags[7])))   /* day>=18 without knights ate the castle-5 savings (5 coins/day) */
            {
                int innerAlive = 0; foreach (var po in AllPortals()) { var dm = po.GetComponent<Damageable>(); if (!po.outerSpawner && (dm == null || dm.hitPoints > 0)) innerAlive++; }
                bool lateGame = innerAlive <= 1 || (am != null && am.flags != null && am.flags[7]);   // worker statue (walls) for the last portal + final wave
                foreach (var su in AllInScene<Statue>())
                {
                    bool archerStatue = su.name.Contains("Archer");
                    if (!archerStatue && !lateGame) continue;
                    bool knightReady = false; foreach (var kn in UnityEngine.Object.FindObjectsOfType<Knight>()) { try { if ((bool)Acc.Call(kn, "CanCharge")) knightReady = true; } catch { } }
                    if (archerStatue && Time.time - _chargePaidAt > 150f) continue;   /* only right after the charge banner (knights march meanwhile): charging it every morning ate all coins and the morning, no charge in days 15-17 */   // guides: charge the archer statue BEFORE every portal attack (old rule skipped it whenever knights were ready: 0 charges in 6 runs)
                    if (!(SafeCanPay(su) || !su.isActiveAndEnabled) || OnCooldown(su.GetInstanceID()) || Mathf.Abs(su.transform.position.x - home) > 200f) continue;
                    if (GameState.Coins < su.price + 3) continue;   // guide: "day 16 charge the archer's statue, then start the crusade" - with the full reserve it was never charged (0 in 6 runs)
                    { float sx = su.transform.position.x; int sside = sx < home ? -1 : 1; if ((sx - WallEdge(sside, home)) * sside > 110f || BigEnemyNear(sx, 40f)) continue; }   // the trip to a statue 89 out cost 20 coins
                    Cool(su.GetInstanceID(), 60f);
                    Status = "Statue: charge " + su.name.Replace("(Clone)", "") + " (" + su.price + ")";
                    Push("goto " + F(PayX(su)) + " 0.3 120"); Push("payid " + su.GetInstanceID() + " " + F(PayX(su))); Push("goto " + F(home) + " 1 40");
                    return true;
                }
            }
            // stone tech from the mason shrine (morning trip)
            if (Managers.techUpgrades != null && !Managers.techUpgrades.stoneBuilding && archers >= 8 && morning && !_armyFirst)
            {
                var shrine = MasonShrine(home);
                if (shrine != null && hour >= 5f && hour < k.dayEnd - 10f && budget >= shrine.price + 3 && Mathf.Abs(shrine.transform.position.x - home) < 220f)
                { Status = "Assault prep: mason shrine (stone)"; Cool(shrine.GetInstanceID(), 30f); Push("goto " + F(PayX(shrine)) + " 0.3 120"); Push("payid " + shrine.GetInstanceID() + " " + F(PayX(shrine))); Push("goto " + F(home) + " 1 40"); return true; }
            }
            if (!assault && day >= 10 && archers >= 8)
            {
                // castle up to "Castle4" (-> level that turns nearby walls to stone and upgrades towers)
                var c4 = Find(payables, x => x is PayableUpgrade && x.name.StartsWith("Castle") && SafeCanPay(x)
                                              && CastleIndex(x.name) >= 1 && CastleIndex(x.name) <= 4);
                if (c4 != null && budget >= c4.price) { Status = "Defence: castle " + c4.name.Replace("(Clone)", "") + " (" + c4.price + ")"; PayAt(c4); return true; }
            }
            if (_armyFirst && !assault) return false;
            // outer wall ring: the border banner (needed to send knights) only exists if the outermost wall
            // is far enough from the campfire -> keep a wall >= 14 units out on both sides
            bool dawnFar = day >= 19 && LiveInnerPortals() <= 2 && Managers.kingdom.isDaytime && hour < 9f && KnightReady();   // far portals only fall to a dawn charge: the morning belongs to the charge check (d22: banner-range trees until h11)
            if (!dawnFar && hour < Managers.kingdom.dayEnd - 4f && HordeSide() == 0 && UnityEngine.Object.FindObjectsOfType<Worker>().Length >= 1)   /* d24 h18: rode out to rebuild the wrecked left wall at dusk into the horde of the dead -158 portal: 12 coins + crown lost */
            {
                for (int side = -1; side <= 1; side += 2)
                {
                    float outer = WallEdge(side, home);
                    if (Mathf.Abs(outer - home) >= 11f) continue;
                    bool bannerHere = false;   // the banner already stands on this side (e.g. outer wall is a wreck) -> nothing to do
                    foreach (var bo in UnityEngine.Object.FindObjectsOfType<PayableBorder>()) if ((bo.transform.position.x - home) * side > 0) bannerHere = true;
                    if (bannerHere) continue;
                    if (!FieldClear(home, side)) continue;   // no wall work out front while enemies are about
                    Payable best = null; float bd = float.MaxValue;
                    foreach (var p in payables)
                    {
                        if (!(p is PayableUpgrade) || !(p.name.StartsWith("Wall") || p.name.Contains("Wreck")) || IsBuiltWall(p) || OnCooldown(p.GetInstanceID()) || !SafeCanPay(p)) continue;
                        float rel = (p.transform.position.x - home) * side;
                        if (rel < 11f || rel > 40f) continue;
                        if (rel < bd) { bd = rel; best = p; }
                    }
                    if (best != null && budget >= best.price + 1) { Status = "Outer wall " + (side < 0 ? "left" : "right") + " (banner range)"; PayAt(best); Cool(best.GetInstanceID(), 120f); return true; }
                    if (best == null)
                    {
                        // wall spots are only buildable on cleared land: cut the nearest tree on this side first
                        Payable tree = null; float td = float.MaxValue;
                        foreach (var p in payables)
                        {
                            if (!p.name.StartsWith("Tree") || OnCooldown(p.GetInstanceID()) || !SafeCanPay(p)) continue;
                            float rel = (p.transform.position.x - home) * side;
                            if (rel < 8f || rel > 40f) continue;
                            if (rel < td) { td = rel; tree = p; }
                        }
                        if (tree != null && budget >= tree.price + 1) { Status = "Banner range " + (side < 0 ? "left" : "right") + ": cut tree"; Cool(tree.GetInstanceID(), 60f); PayAt(tree); return true; }
                    }
                }
            }

            // forward launch point (forum tip): knights die on the long way to far portals -> move the outer wall (and
            // with it the banner) towards the nearest intact portal on a side once the gap is large
            if (assault && hour >= 12f && _fwGateDay != day && UnityEngine.Object.FindObjectsOfType<Knight>().Length >= 1) { _fwGateDay = day; Plugin.Log("FORWARD GATE d" + day + " h" + hour.ToString("0.0") + ": workers " + UnityEngine.Object.FindObjectsOfType<Worker>().Length + " finalWave " + finalWave + " dayEnd " + k.dayEnd.ToString("0.0")); }
            if (assault && !finalWave && (UnityEngine.Object.FindObjectsOfType<Knight>().Length >= 1 || InnerPortalsDead() || (day >= 12 && CastleLevelNow() >= 4)) && UnityEngine.Object.FindObjectsOfType<Worker>().Length >= 2   /* forward walls from day 7 (guide) left thin walls far out: ~60 archer hits there at dusk, castle fell on day 24 */ && hour >= 7f && hour < k.dayEnd - 5f)   // afternoons: mornings are for charges
            {
                for (int side = -1; side <= 1; side += 2)
                {
                    float portalRel = float.MaxValue; bool deadTarget = false;
                    foreach (var po in AllPortals())
                    {
                        var dm = po.GetComponent<Damageable>();
                        if (po.outerSpawner) continue;
                        bool dead = dm != null && dm.hitPoints <= 0;
                        float r = (po.transform.position.x - home) * side;
                        if (r > 0 && r < portalRel) { portalRel = r; deadTarget = dead; }
                    }
                    float outerRel = (WallEdge(side, home) - home) * side;
                    // dead but not crumbled: enemies camping there block its collapse -> bring the archers (outermost wall) close
                    // the last intact portal is usually the far one the knights never reach: move the launch point towards it
                    int intact = 0;
                    foreach (var po2 in AllPortals()) { var dm2 = po2.GetComponent<Damageable>(); if (!po2.outerSpawner && (dm2 == null || dm2.hitPoints > 0)) intact++; }
                    float gapNeeded = deadTarget ? 45f : intact == 1 ? 90f : ForwardGap;
                    if (portalRel == float.MaxValue || portalRel - outerRel < gapNeeded) continue;
                    Payable spot = null, tree = null; float sd = float.MaxValue, td = float.MaxValue;
                    foreach (var p in payables)
                    {
                        bool canPay = false; try { canPay = p.CanPay(); } catch { }   // far payables are inactive (isActiveAndEnabled false): SafeCanPay never let a forward wall be built
                        if (OnCooldown(p.GetInstanceID()) || !canPay) continue;
                        float r = (p.transform.position.x - home) * side;
                        if (r <= outerRel + 8f || r >= portalRel - (deadTarget ? 25f : 60f)) continue;
                        if (p is PayableUpgrade && p.name.StartsWith("Wall") && !IsBuiltWall(p) && (spot == null || r > sd)) { sd = r; spot = p; }   /* farthest slot: the nearest (-41) cut the gap only 137 -> 117, charges still "too late" (286 times) */
                        else if (p.name.StartsWith("Tree") && r < td) { td = r; tree = p; }
                    }
                    if (!deadTarget && spot != null && portalRel - sd > 100f) continue;   /* a slot that still leaves > 100 to the portal is no use (left -49: 109 to go, trips from day 17 delayed the right slot at 83 until day 24) */
                    var pick = (spot != null && tree != null && td < sd) ? tree : spot ?? (portalRel - outerRel < 200f ? tree : null);   /* trees between: the slot at 83 was never selectable (payid "target not selected", 4 trips) - clear the land up to it first */
                    if (UnityEngine.Object.FindObjectsOfType<Archer>().Length < 15 || HordeSide() != 0) pick = null;   // weak defence: no trips far out (d19: 9 archers, king rode to x80, crown lost)

                    if (_fwDiagDay != day * 10 + side + 1) { _fwDiagDay = day * 10 + side + 1; Plugin.Log("FORWARD DIAG d" + day + " h" + hour.ToString("0.0") + " side " + side + ": gap " + (portalRel - outerRel).ToString("0") + " spot " + (spot != null ? spot.name + "@" + spot.transform.position.x.ToString("0") : "-") + " tree " + (tree != null ? tree.transform.position.x.ToString("0") : "-") + " budget " + budget + " reserve " + AssaultReserve(false)); }   /* portal 182 out (gap ~144) was never reachable: march 12.8 h */   // clearing a whole forest for a far portal eats the charge money
                    bool unreachable = !deadTarget && portalRel - outerRel > 130f;   // no charge can finish before dusk: the forward wall comes before more shields (90 knight-days were "too late (march)")
                    if (pick != null && (budget - AssaultReserve(false) >= pick.price + 2 || (unreachable && GameState.Coins >= pick.price + 6)))
                    {
                        Status = "Forward wall " + (side < 0 ? "left" : "right") + (spot != null ? "" : ": cut tree") + " (portal gap " + (portalRel - outerRel).ToString("0") + ")";
                        Cool(pick.GetInstanceID(), 90f); PayAt(pick); return true;
                    }
                }
            }
            if (assault && morning && hour >= 7f && _knightDiagDay != day)
            {
                var kd = UnityEngine.Object.FindObjectsOfType<Knight>();
                if (kd.Length > 0)
                {
                    _knightDiagDay = day;
                    var sb = new System.Text.StringBuilder("KNIGHTS d" + day + " h" + hour.ToString("0.0") + ":");
                    foreach (var kn in kd) { bool cc = false; try { cc = (bool)Acc.Call(kn, "CanCharge"); } catch { } int kc = -1; try { kc = Acc.Wallet(kn).coins; } catch { } sb.Append(" [x" + kn.transform.position.x.ToString("0") + " canCharge=" + cc + " coins=" + kc + "]"); }
                    Plugin.Log(sb.ToString());
                }
            }
            if (assault && !finalWave && AssaultSaving(payables, day, hour, home, px)) return true;
            // catapults (workshop, castle level 3+): defensive artillery at the border, pushed there by workers
            if (UnityEngine.Object.FindObjectsOfType<Worker>().Length >= 2)
            {
                var ws = Find(payables, x => x is PayableWorkshop && SafeCanPay(x), home);
                if (UseCatapults && ws != null && hour >= 12f && budget - AssaultReserve(true) >= ws.price + 3) { Status = "Buy catapult (" + ws.price + ")"; PayAt(ws); return true; }
            }
            if (finalWave || !assault) return false;   // survive mode / all inner portals gone: only defend
            RebalanceKnights(home);
            var knights = UnityEngine.Object.FindObjectsOfType<Knight>();
            // ready to charge: at least 2 knights, each with a coin of armour (waiting for 4 fully armed knights took
            // until the next boss night, which killed them before any charge)
            // charge every morning as soon as a knight is ready (the game's own CanCharge: escort archers assembled).
            // Coins in the purse are a bonus, not a requirement - after a charge they are gone and refilling rarely works.
            bool armed = false;
            foreach (var kn in knights) { try { if ((bool)Acc.Call(kn, "CanCharge")) armed = true; } catch { } }
            // charge: pay the border banner while knights with archers are ready (and armed)
            bool recovery = _bossNightDay == day - 1;
            if (morning && hour >= 5f && knights.Length > 0 && _chargeDiagDay != day)
            {
                _chargeDiagDay = day;
                var bl = new System.Text.StringBuilder();
                foreach (var bo in Resources.FindObjectsOfTypeAll<PayableBorder>()) { if (bo == null || bo.hideFlags != HideFlags.None || !bo.gameObject.scene.IsValid()) continue; bool cp = false; try { cp = bo.CanPay(); } catch { } bl.Append(" " + bo.transform.position.x.ToString("0") + "$" + bo.price + (bo.isActiveAndEnabled ? "" : "(inactive)") + (cp ? "" : "!")); }
                Plugin.Log("CHARGE CHECK d" + day + " h" + hour.ToString("0.0") + ": knights " + knights.Length + " armed(CanCharge)=" + armed + " archers " + archers + "/" + ChargeArchers
                    + " chargeSide=" + ChargeSide() + " shieldShops=[" + string.Join(",", System.Array.ConvertAll(Resources.FindObjectsOfTypeAll<PayableShield>(), ps => { if (ps == null || !ps.gameObject.scene.IsValid()) return "-"; bool cp = false; try { cp = ps.CanPay(); } catch { } return ps.transform.position.x.ToString("0") + (ps.isActiveAndEnabled ? "" : "i") + (cp ? "" : "!") + "$" + ps.price; })) + "]" + " shieldsWaiting=" + ShieldsWaiting() + " peasants=" + UnityEngine.Object.FindObjectsOfType<Peasant>().Length + " muster=" + MusterPhase() + " recovery=" + recovery + " clearL=" + FieldClear(home, -1) + " clearR=" + FieldClear(home, 1) + " budget " + budget + " banners" + bl);
            }
            bool lastPortalReady = LiveInnerPortals() != 1 || (archers >= FinalArchers && budget >= FinalBank) || (day >= 21 && archers >= 12 && budget >= 4);   /* waited day 22-31 for 16/10 with 14-17 live archers and 8-12 coins: Safe in 30 lost */
            if (!lastPortalReady && morning && _finalPrepDay != day) { _finalPrepDay = day; Plugin.Log("FINAL PREP d" + day + ": last portal waits - archers " + archers + "/" + FinalArchers + " budget " + budget + "/" + FinalBank); }
            if (lastPortalReady && k.isDaytime && hour < k.dayEnd - 5f && hour >= 5f && armed && archers >= ChargeArchers &&   /* coins arrive during the day (hunting): morning-only charges never had the banner price */ (recovery || FieldClear(home, -1) || FieldClear(home, 1)))
            {
                // banner on the side of the nearest intact inner portal (each charge goes to that side's portal)
                float bestPd = float.MaxValue; int pside = 0;
                foreach (var po in AllPortals())
                {
                    var dm = po.GetComponent<Damageable>();
                    if (po.outerSpawner || (dm != null && dm.hitPoints <= 0)) continue;   // knights only charge living portals (CanCharge is false otherwise)
                    float pd = Mathf.Abs(po.transform.position.x - home);
                    int ps = po.transform.position.x < home ? -1 : 1;
                    if (!FieldClear(home, ps)) continue;             // enemies (e.g. boulder throwers) in front of that wall: other side
                    // knights march ~13 units per game hour: a charge starting at h10-13 reached a portal 124 beyond the wall only at
                    // nightfall and turned back (run with castle 5 on day 11 never destroyed a portal). Hike + ~3 h fight before dark.
                    float march = Mathf.Max(0f, pd - Mathf.Abs(WallEdge(ps, home) - home)) / 13f;
                    int readyNow = 0; foreach (var kn in knights) { try { if ((bool)Acc.Call(kn, "CanCharge")) readyNow++; } catch { } }
                    int readySide = 0; foreach (var kn in knights) { try { if ((kn.transform.position.x - home) * ps > 0 && (bool)Acc.Call(kn, "CanCharge")) readySide++; } catch { } }
                    // only this side's knights march (run d18: 4 ready, 2 charged -> estimate 3 h, real fight 6.5 h, portal fell at dusk, escorts died)
                    float fight = Mathf.Clamp(12f / Mathf.Max(1, readySide), 3f, 8f) + 1f;   /* calibrated: charge h5.3 -> portal 110 dead h18.5 = 6.2 h march + 7 h fight; 14/n+1.5 blocked every dawn charge to 126 for 8 days */   // +assembly; run d17/18: 2 knights left h5.5-6.2, portals fell at ~h20-24 -> horde spawned on the escorts at night   // measured: 2 knights took ~6 h for a 100-hp portal (78 -> 24 -> 0 from h16 to h20)
                    if (hour + march + fight > k.dayEnd + ((day >= 22 && LiveInnerPortals() <= 2) || (day >= 19 && LiveInnerPortals() <= 3) ? 3f : 0.5f)) {   /* late game, only the far portals left (154/170 from home, no forward slot): fight on into the evening or never */   /* +0.5: checks at h6.2-6.9 missed 126/154 by 0.1-0.2 h on 3 days */   /* no dawn exception: 90 of 138 archer hits were escorts 80-160 out at dusk (arrival ~h15) */   /* at dawn always: a portal 162 out fell to a dawn charge, the estimate is pessimistic */ if (_chargeLateLog != day * 1000 + (int)pd) { _chargeLateLog = day * 1000 + (int)pd; Plugin.Log("CHARGE too late d" + day + " h" + hour.ToString("0.0") + ": portal " + pd.ToString("0") + " out needs " + march.ToString("0.0") + " h march - wait for dawn"); } continue; }
                    // that side needs a payable banner and a ready knight standing there (day 9/10: the nearest portal was
                    // right, the only knight and the only payable banner left -> no charge, Tenth Day missed)
                    bool bannerOk = false; foreach (var bo in UnityEngine.Object.FindObjectsOfType<PayableBorder>()) { bool cp = false; try { cp = bo.CanPay(); } catch { } if ((bo.transform.position.x - home) * ps > 0 && cp) bannerOk = true; }   // no isActiveAndEnabled: banners ~20 away were "not payable" at dawn
                    int readyHere = 0, weakHere = 0; foreach (var kn in knights) { try { int kcn = Acc.Wallet(kn).coins; if ((kn.transform.position.x - home) * ps > 0 && (bool)Acc.Call(kn, "CanCharge")) { if (kcn >= 3 || day >= 26) readyHere++; else weakHere++; }   /* run: right knights with 1 coin died at portal 122 twice (27 / 64 dmg), left ones with 3-6 coins killed portal 110 */ } catch { } }
                    // each knight takes 4 escort archers; single-knight charges failed and cost ~30 archers between day 13 and 21
                    // (archers 22 -> 10, made 22 -> 41). Guide: 2 knights per side. Alone only from day 22 (schedule).
                    // user decision (direction 2): muster first, then strike in quick succession. Single knights used to die one by one
                    // before enough were together (seeded map: mostly 1 knight, 1-2 portals by day 24).
                    if (!_blitz && (knights.Length >= BlitzKnights || day >= BlitzLatestDay)) { _blitz = true; Plugin.Log("BLITZ starts d" + day + " with " + knights.Length + " knights"); }
                    // a banner sends EVERY ready knight with 4 escorts each: keep 10 archers home (blitz with 4 knights left 8 of 28
                    // archers, a boss walked in that evening, game over day 17)
                    int readyAll = 0; foreach (var kn in knights) { try { if ((bool)Acc.Call(kn, "CanCharge")) readyAll++; } catch { } }
                    bool homeSafe = archers >= 4 * Mathf.Max(1, readySide) + (day >= 20 || LiveInnerPortals() <= 3 ? 2 : (march < 7f ? 8 : 14));   /* day 20+: 16-18 archers after the first portal never reached 4n+8 -> no second charge in 4 runs; walls + no boss day hold the camp */   /* short march from a forward wall: back before dusk; 17-21 archers blocked the 5.8 h charge to 162 for 6 days */   /* +10: charges d17+d18 left 9 archers (27 -> 9), crown lost d19 */   /* only this side marches: 4x4+10 blocked 8-coin knights on days 16-19 (archers 21-25) */   /* each portal kill releases its queue (55-73 enemies) at the wall: 6 at home -> game over d19 */   // 10 kept the blitz waiting for 6 days (archers stuck at 19-21)
                    if (_blitz && readyHere >= 1 && !homeSafe && _homeLogDay != day) { _homeLogDay = day; Plugin.Log("CHARGE waits d" + day + ": archers " + archers + " < 4x" + readyAll + " escorts + 6 home"); }
                    bool bossToday = BossWaveOn(day) && !(LiveInnerPortals() == 1 && day >= 22);
                    if (bossToday && _bossSkipLog != day) { _bossSkipLog = day; Plugin.Log("CHARGE skipped d" + day + ": boss wave tonight - escorts stay home"); }
                    // horde still alive after a portal kill (run d19: 17 enemies left, charge cost 15 archers and all knights)
                    int aliveEn = 0; foreach (var en in UnityEngine.Object.FindObjectsOfType<Enemy>()) { float er = (en.transform.position.x - home) * ps, wr = (WallEdge(ps, home) - home) * ps; if (er > 0 && er < wr + 50f) aliveEn++; }   /* only near our wall: enemies idling at the living far portal blocked d21-24 */   /* only this side: 12-38 stragglers elsewhere blocked days 21-24 */ bool hordeOut = HordeSide() == ps || aliveEn > Mathf.Max(8, 6 * readySide);   /* seed 73147089: 17-26 enemies sat in front of the right wall nearly every day -> 3-4 knights + escorts may push through */
                    if (hordeOut && _hordeSkipLog != day) { _hordeSkipLog = day; Plugin.Log("CHARGE skipped d" + day + ": horde out (" + aliveEn + " enemies on side " + ps + ")"); }
                    bool knightOk = _blitz && readyHere >= 1 && weakHere == 0 &&   /* a banner sends every ready knight of the side: one weak knight dies (d19: 1+3 coins, both lost) */ homeSafe && !bossToday && !hordeOut;   /* 91 charges / 36 portals: frequency matters more - the 3-knight rule blocked charges (58 knight-days "knight not ready") */   /* 2-knight charges rarely destroyed a portal (7 runs: 0-2 portals by day 24) - concentrate */
                    if (!bannerOk || !knightOk) { if (_chargeSkipLog != day * 10 + (ps + 1)) { _chargeSkipLog = day * 10 + (ps + 1); Plugin.Log("CHARGE skip d" + day + " h" + hour.ToString("0.0") + " side " + ps + " portal " + pd.ToString("0") + ": bannerOk=" + bannerOk + " knightOk=" + knightOk); } continue; }
                    float score = pd + (ps == ChargeSide() ? 0f : 80f);   // main side first (both of its portals), then the camp side
                    if (score < bestPd) { bestPd = score; pside = ps; }
                }
                if (pside == 0) return false;
                var border = Find(UnityEngine.Object.FindObjectsOfType<PayableBorder>(), x => { bool cp = false; try { cp = x.CanPay(); } catch { } return cp && (x.transform.position.x - home) * pside > 0; }, px);
                if (border != null && (budget >= border.price || ((day >= 20 || LiveInnerPortals() <= 3) && GameState.Coins >= border.price)))
                {
                    // charge tracking: a knight first walks to every coin near his wall (hours of delay -> night fight).
                    // Pick those coins up ourselves first.
                    int picked = 0;
                    foreach (var c in UnityEngine.Object.FindObjectsOfType<Coin>())
                    {
                        if (c.pickedUp || picked >= 4) continue;
                        float cx = c.transform.position.x; bool nearKnight = false;
                        foreach (var kn in knights) if ((kn.transform.position.x - home) * pside > 0 && Mathf.Abs(kn.transform.position.x - cx) < 12f) nearKnight = true;
                        if (!nearKnight) continue;
                        Push("goto " + F(cx) + " 0.3 10"); picked++;
                    }
                }
                if (border != null && (budget >= border.price || ((day >= 20 || LiveInnerPortals() <= 3) && GameState.Coins >= border.price))) {   /* budget already keeps the 4-coin crown guard */ Status = "Assault: knights CHARGE (" + border.name.Replace("(Clone)", "") + ")"; Cool(border.GetInstanceID(), 60f); _chargeTrackUntil = Time.time + 24f * 10f; _chargePaidAt = Time.time; _chargeTrackNext = 0f; PayAt(border); return true; }
            }
            // shields -> knights
            var shield = ShieldShop(payables, home, 999);
            if (shield != null && UnityEngine.Object.FindObjectsOfType<Knight>().Length + ShieldsWaiting() < KnightGoal && ((MusterPhase() || _blitz) ? Affordable(shield.price) : budget - (UnityEngine.Object.FindObjectsOfType<Knight>().Length >= 2 ? AssaultReserve(false) : 0) >= shield.price + 3 + (UnityEngine.Object.FindObjectsOfType<Knight>().Length >= 1 ? 4 : 0)))   /* muster: the shield reserve blocked the shield purchase itself (4 shields in a whole run, all at night) */ { Status = "Assault: buy shield (" + shield.price + ")"; PayAt(shield); return true; }
            // arm the knights: coins in a knight's purse are knocked out before he loses his shield
            Knight poor = null; int poorCoins = 99;
            foreach (var kn in knights)
            {
                int kc = 0; try { kc = Acc.Wallet(kn).coins; } catch { }
                if (kc < KnightArmor && kc < poorCoins && !OnCooldown(kn.GetInstanceID())) { poorCoins = kc; poor = kn; }
            }
            if (poor != null && k.isDaytime && (!KnightReadyWindow() || poorCoins < 3) && Time.time - _chargePaidAt > 24f * 10f && (poorCoins < 1 ? budget >= 2 : budget >= 4 + 3))   /* charge tracking: knights sat in GrabCoin for hours after the banner was paid */   // keep the banner price once every knight has a coin
            {
                Cool(poor.GetInstanceID(), 6f);
                Status = "Assault: arm knight (" + poorCoins + "/" + KnightArmor + " coins)";
                Push("walkto " + F(poor.transform.position.x) + " 0.6 20"); Push("tap 2"); Push("wait 1.5"); return true;
            }
            return false;
        }

        /// <summary>Castle level built so far (0 = camp). Run with 47 archers had castle 5 only on day 18: no portal by day 21.</summary>
        public static int CastleLevelNow()
        {
            int lv = 0; foreach (var c in UnityEngine.Object.FindObjectsOfType<Castle>()) lv = Mathf.Max(lv, (int)c.level); return lv;
        }
        /// <summary>Archer cap for the assault race: before castle 5 the coins belong to the castle (shields = knights).</summary>
        public static int PreCastleArcherCap(int normalCap)
        {
            if (Plugin.Instance == null || Plugin.Instance.Brain == null || Plugin.Instance.Brain.Mode != "master") return normalCap;
            return CastleLevelNow() < 5 ? Mathf.Min(normalCap, 30) : MusterPhase() ? Mathf.Min(normalCap, 24) : normalCap;   /* muster: 28 archers but 1 knight on day 18 - the bows ate the shield money */   /* guides: keep recruiting archers the whole run (26 stalled at 17-23) */   // muster: 26 archers = 4 knights x 4 escorts + 10 home; the rest of the coins go into shields (army grew to 33, budget for shields stayed 5-7)
        }

        static int CastleIndex(string name)
        {
            int i = 6, n;
            if (name.Length > 6 && int.TryParse(name.Substring(6, 1), out n)) i = n;
            return i;
        }

        bool GiftPending()
        {
            if ((Mode != "master" && Mode != "survive") || Campaign.Has(Campaign.SecondDay) == true) return false;
            var am = Managers.achievements;
            if (am == null || am.flags == null || am.flags[2]) return false;   // FreeWallBuilt already set this run
            return am.counters[1] <= 1;
        }

        /// <summary>Upgrade the castle as soon as its cooldown ends during achievement-days 0..1.</summary>
        bool GiftCastleDue(float px, float home, int coins)
        {
            if (!GiftPending()) return false;
            var payables = UnityEngine.Object.FindObjectsOfType<Payable>();
            var c = Find(payables, x => x is PayableUpgrade && x.name.StartsWith("Castle") && !x.name.StartsWith("Castle0") && SafeCanPay(x));
            if (c == null || coins < c.price) return false;
            if (Mathf.Abs(c.transform.position.x - px) > 25f) return false;   // only when near home (night safe)
            _safeMode = true;
            Status = "Castle upgrade for gift (" + c.name + ")";
            PayAt(c); return true;
        }

        /// <summary>The innermost foundation right of the castle (within 12) is kept free for the castle's free wall.</summary>
        Payable GiftFoundation(Payable[] payables, float home)
        {
            if (!GiftPending()) return null;
            Payable best = null; float bd = 12f;
            foreach (var p in payables)
            {
                if (!(p is PayableUpgrade) || !p.name.StartsWith("Wall0")) continue;
                float rel = p.transform.position.x - home;
                if (rel <= 0 || rel > bd) continue;
                bd = rel; best = p;
            }
            return best;
        }

        /// <summary>Checked several times per second: abort the running plan when it became dangerous.</summary>
        public bool ShouldInterrupt()
        {
            if (_safeMode || Mode == "pacifist") return false;
            // phases driven by the record strategy: use its own guard (it knows its flight/retreat moves)
            if ((Mode == "survive" || Mode == "master" || Mode == "feast") && _legacy != null && !Status.StartsWith("Assault") && !Status.StartsWith("Economy") && !Status.StartsWith("Defence"))
                return _legacy.ShouldInterrupt();
            var p = GameState.Player; var k = Managers.kingdom; var g = Managers.game;
            if (p == null || k == null || g == null || (int)g.gameState != 2) return false;
            float px = GameState.PX, home = k.campfirePosition, hour = GameState.Hour; int day = GameState.Day;
            bool evening = hour >= k.dayEnd - 1.5f - Mathf.Max(0f, Mathf.Abs(GameState.PX - k.campfirePosition) - 15f) / 30f ||   /* far out: leave earlier (gallop ~35 units per game hour); day 5 game over 127 out at dusk */ (!k.isDaytime && !(day == 0 && hour < 12f));
            float l = WallEdge(-1, home), r = WallEdge(1, home);
            if (evening && (px < l - 0.5f || px > r + 0.5f)) { Status = "Interrupt: dusk"; return true; }
            var e = NearestEnemy(px);
            if (e != null && Mathf.Abs(e.transform.position.x - px) < 9f && !WallBetween(px, e.transform.position.x))
            {
                // paying the charge banner (outside the wall): dead portals keep spawning trolls, so small ones must not
                // abort it (day 21-23: every banner payment was interrupted, the knights never left)
                bool big = e.GetComponent<Boss>() != null || e.GetComponent<Ogre>() != null || e.GetComponent<Squid>() != null;
                if (Status.StartsWith("Assault: knights CHARGE") && !big && GameState.Coins >= 6) return false;
                Status = "Interrupt: enemy"; return true;
            }
            return false;
        }

        int WorkerTarget(int day, int archers, bool acrePhase)
        {
            if (day == 0) return 1;
            if (acrePhase) return 6;                   // clearing for the acre
            return Mathf.Clamp(archers / 4, 3, 6);
        }

        Payable _farmTree; int _farmDiagDay = -1;
        void PayAt(Payable py)
        {
            // forum (user): never clear the trees of a beggar camp - a camp never comes back (farm/forward-wall/gap clearing did that)
            if (py != null && py.name.StartsWith("Tree") && !(py == _farmTree && GameState.Day >= 5) && !(py == _farmWallTree && UnityEngine.Object.FindObjectsOfType<BeggarCamp>().Length >= 2)) {   /* farm wall: seed 73147089 has a camp next to the wall slot at 34 - the farm (income) beats one of 3 camps (guide: keep one camp) */ foreach (var bc in UnityEngine.Object.FindObjectsOfType<BeggarCamp>()) if (Mathf.Abs(bc.transform.position.x - py.transform.position.x) < 15f) { Cool(py.GetInstanceID(), 600f); Push("wait 0.3"); return; } }
            // crown guard decided here, before riding to the shop (hundreds of "skipped - crown guard" scythe trips in one run)
            if (Mode == "master" && !(py is PayableBorder) && !Affordable(py.price)) { Cool(py.GetInstanceID(), 20f); Push("wait 0.5"); return; }
            Cool(py.GetInstanceID(), 6f);
            float x = PayX(py), d = Mathf.Abs(x - GameState.PX);
            if (d > 8f) Push("goto " + F(x + (GameState.PX < x ? -3f : 3f)) + " 1.5 " + F(Mathf.Max(20f, d * 0.6f)));   // gallop the long way (walking everywhere wasted hours a day)
            Push("walkto " + F(x) + " 0.3");
            Push("payid " + py.GetInstanceID() + " " + F(x));
        }

        /// <summary>x of the payable's trigger (selection uses the collider, which can be offset from the transform).</summary>
        public static float PayX(Payable py)
        {
            var col = py.GetComponent<Collider2D>();
            return col != null ? col.bounds.center.x : py.transform.position.x;
        }

        // ----- helpers -----
        static string F(float f) { return f.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture); }
        static bool Between(float x, float a, float b) { return x >= a && x <= b; }
        static bool SafeCanPay(Payable p) { try { return p.isActiveAndEnabled && p.CanPay(); } catch { return false; } }

        Payable Find(Payable[] arr, Func<Payable, bool> pred, float near = 0f)
        {
            Payable best = null; float bd = float.MaxValue;
            foreach (var p in arr)
            {
                if (p == null || OnCooldown(p.GetInstanceID()) || !pred(p)) continue;
                float d = Mathf.Abs(p.transform.position.x - near);
                if (d < bd) { bd = d; best = p; }
            }
            return best;
        }

        /// <summary>Outermost intact wall on a side (or the kingdom border if none).</summary>
        /// <summary>True if a built farm stands outside (or right at) the outer wall: farmers there die at night.</summary>
        static bool FarmsExposed(float home)
        {
            foreach (var fh in UnityEngine.Object.FindObjectsOfType<Farmhouse>())
            {
                if (fh.level <= 0) continue;
                float x = fh.transform.position.x; int side = x < home ? -1 : 1;
                if ((WallEdge(side, home) - home) * side < (x - home) * side + 4f) return true;
            }
            return false;
        }

        /// <summary>Unbuilt wall spot just beyond a farm that stands outside the outer wall (or null).</summary>
        Payable FarmWall(Payable[] payables, float home)
        {
            for (int side = -1; side <= 1; side += 2)
            {
                float farRel = 0f;
                foreach (var fh in UnityEngine.Object.FindObjectsOfType<Farmhouse>())
                {
                    float rel = (fh.transform.position.x - home) * side;
                    if (fh.level > 0 && rel > farRel && rel < 70f) farRel = rel;
                }
                if (farRel <= 0f || (WallEdge(side, home) - home) * side > farRel + 6f) continue;
                // a wall construction site beyond the farm already exists -> nothing to do on this side
                bool pending = false;
                foreach (var b in UnityEngine.Object.FindObjectsOfType<WorkableBuilding>())
                    if (b.name.Contains("Wall") && (b.transform.position.x - home) * side > farRel + 6f) pending = true;
                if (pending) continue;
                Payable best = null; float bd = float.MaxValue;
                foreach (var p in payables)
                {
                    if (!(p is PayableUpgrade) || !p.name.StartsWith("Wall") || IsBuiltWall(p) || OnCooldown(p.GetInstanceID()) || !SafeCanPay(p)) continue;
                    float rel = (p.transform.position.x - home) * side;
                    if (rel < farRel + 6f || rel > farRel + 35f) continue;
                    if (rel < bd) { bd = rel; best = p; }
                }
                if (best != null) return best;
                // wall spots beyond the farm are still in the forest: cut the nearest tree beyond the farm (capped -
                // on some maps the spot never becomes buildable and the clearing ate the army money)
                if (_farmWallTrees >= FarmWallTreeCap) continue;
                foreach (var p in payables)
                {
                    if (!p.name.StartsWith("Tree") || OnCooldown(p.GetInstanceID()) || !SafeCanPay(p)) continue;
                    float rel = (p.transform.position.x - home) * side;
                    if (rel < farRel || rel > farRel + 40f) continue;
                    if (rel < bd) { bd = rel; best = p; }
                }
                if (best != null) return best;
            }
            return null;
        }

        static float WallEdge(int side, float home)
        {
            float edge = home + side * 6f;
            // the kingdom's own outer-wall tracking: FindObjectsOfType misses walls that are deactivated far from the camera
            try
            {
                var ow = Managers.kingdom.outerWall;
                if (ow != null)
                {
                    var w = side < 0 ? ow.left : ow.right;
                    if (w != null)
                    {
                        float wx = w.transform.position.x;
                        if (side < 0 && wx < edge) edge = wx;
                        if (side > 0 && wx > edge) edge = wx;
                    }
                }
            }
            catch { }
            foreach (var w in UnityEngine.Object.FindObjectsOfType<Wall>())
            {
                float x = w.transform.position.x;
                if (side < 0 && x < edge) edge = x;
                if (side > 0 && x > edge) edge = x;
            }
            return edge;
        }

        /// <summary>Finished walls + construction sites on one side of home.</summary>
        static int WallsOnSide(int side, float home)
        {
            int n = 0;
            foreach (var w in UnityEngine.Object.FindObjectsOfType<Wall>())
                if ((w.transform.position.x - home) * side > 0 && w.isIntact) n++;
            foreach (var b in UnityEngine.Object.FindObjectsOfType<WorkableBuilding>())
                if ((b.transform.position.x - home) * side > 0 && b.name.Contains("Wall") && b.GetComponent<Wall>() == null) n++;
            return n;
        }

        static bool IsBuiltWall(Payable p)
        {
            // upgrade payables of existing walls sit on the Wall object itself
            return p.GetComponent<Wall>() != null || (p.transform.parent != null && p.transform.parent.GetComponent<Wall>() != null);
        }

        Payable WallSpotOnSide(Payable[] payables, float home, int side)
        {
            Payable best = null; float bd = float.MaxValue;
            var keep = GiftFoundation(payables, home);
            foreach (var p in payables)
            {
                if (p == keep) continue;
                if (!(p is PayableUpgrade) || !(p.name.StartsWith("Wall") || p.name.Contains("Wreck")) || OnCooldown(p.GetInstanceID()) || !SafeCanPay(p)) continue;
                if (IsBuiltWall(p)) continue;
                float rel = (p.transform.position.x - home) * side;
                if (rel <= 0 || rel > 45f) continue;
                if (rel < bd) { bd = rel; best = p; }
            }
            return best;
        }

        public static bool WallBetween(float a, float b)
        {
            float lo = Mathf.Min(a, b), hi = Mathf.Max(a, b);
            foreach (var w in UnityEngine.Object.FindObjectsOfType<Wall>())
            {
                float x = w.transform.position.x;
                if (x > lo && x < hi && w.isIntact) return true;
            }
            return false;
        }

        Payable InnerWallSpot(Payable[] payables, float home)
        {
            // only build a new wall if there is no wall yet between it and home (keep the ring compact)
            Payable best = null; float bd = float.MaxValue;
            var keep = GiftFoundation(payables, home);
            foreach (var p in payables)
            {
                if (p == keep) continue;
                if (!(p is PayableUpgrade) || !p.name.StartsWith("Wall0") || OnCooldown(p.GetInstanceID()) || !SafeCanPay(p)) continue;
                float d = Mathf.Abs(p.transform.position.x - home);
                if (d > 45f) continue;
                if (d < bd) { bd = d; best = p; }
            }
            return best;
        }

        Payable EdgeTree(Payable[] payables, Kingdom k)
        {
            // choose a chop-able tree closest to the forest edge on the narrower side
            float home = k.campfirePosition;
            int side = (home - k.leftForest) < (k.rightForest - home) ? -1 : 1;
            for (int attempt = 0; attempt < 2; attempt++, side = -side)
            {
                float edge = side < 0 ? k.leftForest : k.rightForest;
                Payable best = null; float bd = float.MaxValue;
                foreach (var p in payables)
                {
                    if (!(p is PayableTree) || OnCooldown(p.GetInstanceID()) || !SafeCanPay(p)) continue;
                    float x = p.transform.position.x;
                    if (side < 0 ? x > edge + 2f : x < edge - 2f) continue;
                    float d = Mathf.Abs(x - edge);
                    if (d > 25f) continue;
                    if (d < bd) { bd = d; best = p; }
                }
                if (best != null) return best;
            }
            return null;
        }

        // enemies that have not moved for a while are ignored (frozen leftovers after loading a save)
        static readonly Dictionary<int, Vector2> _enemyTrack = new Dictionary<int, Vector2>();   // id -> (last x, time it last moved)
        public static bool IsLiveEnemy(Enemy e)
        {
            if (e == null || !e.isActiveAndEnabled) return false;
            int id = e.GetInstanceID(); float x = e.transform.position.x; Vector2 t;
            if (!_enemyTrack.TryGetValue(id, out t) || Mathf.Abs(t.x - x) > 0.2f) { _enemyTrack[id] = new Vector2(x, Time.time); return true; }
            return Time.time - t.y < 20f;
        }

        Enemy NearestEnemy(float px)
        {
            Enemy best = null; float bd = float.MaxValue;
            foreach (var e in UnityEngine.Object.FindObjectsOfType<Enemy>())
            {
                if (!IsLiveEnemy(e)) continue;
                float d = Mathf.Abs(e.transform.position.x - px);
                if (d < bd) { bd = d; best = e; }
            }
            return best;
        }

        Coin NearestCoin(float px, float minX, float maxX)
        {
            if (Mode == "master" && GameState.Coins >= PurseCap + 3) return null;   // bag overflows at ~39-42: leave coins on the ground until something was bought
            Coin best = null; float bd = float.MaxValue;
            foreach (var c in UnityEngine.Object.FindObjectsOfType<Coin>())
            {
                if (c.pickedUp || OnCooldown(c.GetInstanceID())) continue;
                if (c.droppedByPlayer && Time.time - _lastTap < 15f) continue;   // leave recruitment coins for the beggars
                float x = c.transform.position.x;
                if (x < minX || x > maxX) continue;
                if (c.transform.position.y < -3f) continue; // fell in water
                float d = Mathf.Abs(x - px);
                if (d < bd) { bd = d; best = c; }
            }
            return best;
        }

        Beggar NearestBeggar(float px, float minX, float maxX)
        {
            Beggar best = null; float bd = float.MaxValue;
            foreach (var b in UnityEngine.Object.FindObjectsOfType<Beggar>())
            {
                float x = b.transform.position.x;
                if (x < minX || x > maxX || OnCooldown(b.GetInstanceID())) continue;
                if (Managers.kingdom != null && TooLateForBeggar(x)) continue;   /* run with 29 coins income ended with 10 unspent coins: the evening archer coins need a night trip to a camp */   // army1: day counter 0 lasts until dawn - camps next to the town centre are fine at night   // day-4 game over: recruited a beggar 98 out at 16:30
                if (Mode == "master" && Managers.kingdom != null && GameState.Hour < 7f) { float hmB = Managers.kingdom.campfirePosition; if (x < WallEdge(-1, hmB) || x > WallEdge(1, hmB)) continue; }   // dawn: the night's enemies are still out (recruit trip at h5.3 lost 21 coins and the crown, day 20)
                bool nearPortal = false;
                foreach (var po in AllPortals()) if (Mathf.Abs(po.transform.position.x - x) < 25f) nearPortal = true;
                if (nearPortal) continue;
                float d = Mathf.Abs(x - px);
                if (d < bd) { bd = d; best = b; }
            }
            return best;
        }
    }
}
