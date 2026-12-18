using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using Norsemen;
using UnityEngine;

namespace NorsemanNpcRp
{
    /// <summary>
    /// Represailles des gardes (allegence).
    ///
    /// Regles :
    ///   - un garde frappe par un joueur (ou par un PNJ RP) se defend, meme si
    ///     l'agresseur est de sa propre allegence ;
    ///   - un garde qui TEMOIGNE d'une agression sur un PNJ proche ne s'interesse
    ///     qu'a un agresseur d'allegence ETRANGERE (systeme d'allegence du mod :
    ///     career du joueur vs faction/clan du PNJ) ;
    ///   - un groupe de joueurs : le garde ne cible que les joueurs d'allegence
    ///     etrangere, les allies restent ignores.
    ///
    /// Pourquoi le "detampage" virtuel : dans le jeu, un viking tampon ne peut
    /// pas cibler un joueur (VikingAI.SetTarget teste !m_viking.IsTamed()) et
    /// FactionManager.IsEnemyToPlayers renvoie false pour un PNJ tampon. On
    /// leve donc le statut de tampon POUR LE TEMPS DE LA PROVOCATION (patch de
    /// Character.IsTamed, rien n'est ecrit dans le ZDO), et on tranche ensuite
    /// l'hostilite joueur par joueur dans le patch BaseAI.IsEnemy du mod :
    ///   - l'agresseur direct  -> ennemi (meme de sa propre allegence)
    ///   - un joueur etranger   -> ennemi (systeme d'allegence)
    ///   - un joueur allie      -> explicitement NON ennemi
    /// </summary>
    internal static class RpNpcCombat
    {
        internal static bool Enabled = true;
        internal static float WitnessRadius = 20f;
        internal static float ProvokeSeconds = 60f;
        internal static bool Verbose = false;

        private static ConfigEntry<bool> _enabled;
        private static ConfigEntry<float> _radius;
        private static ConfigEntry<float> _provokeSeconds;
        private static ConfigEntry<bool> _verbose;

        private sealed class Provocation
        {
            public Viking Guard;
            public Character Aggressor;
            public BaseAI Ai;
            public VikingAI VikingAi;
            public float Until;
            public float NextAssert;
            public string AggressorName;
            public string Reason;
        }

        private static readonly Dictionary<int, Provocation> Provoked = new Dictionary<int, Provocation>();
        private static bool _rpcRegistered;

        // --- cache des reflexions (resolu une seule fois) ---
        private static MethodInfo _setAlerted;
        private static MethodInfo _setEmotion;
        private static MethodInfo _setMovement;
        private static MethodInfo _setTarget;
        private static FieldInfo _targetField;
        private static bool _cacheReady;

        // --- suivi du joueur le plus proche (1 lecture/seconde) ---
        private static float _nextPlayerScan;
        private static Vector3 _playerPos;
        private static bool _playerKnown;

        // ------------------------------------------------------------------ installation
        internal static void Apply(Harmony harmony, ConfigFile config)
        {
            try
            {
                if (config != null)
                {
                    _enabled = config.Bind("Combat", "GuardRetaliation", true,
                        "Les gardes RP ripostent quand ils sont frappes, et temoignent les agressions d'allegence etrangere.");
                    _radius = config.Bind("Combat", "WitnessRadius", 20f,
                        "Rayon (m) dans lequel un garde temoin d'une agression devient hostile.");
                    _provokeSeconds = config.Bind("Combat", "ProvokeSeconds", 60f,
                        "Duree (s) pendant laquelle le garde reste hostile apres la provocation.");
                    _verbose = config.Bind("Combat", "Verbose", false,
                        "Log detaille des provoquations.");
                    Enabled = _enabled.Value;
                    WitnessRadius = _radius.Value;
                    ProvokeSeconds = _provokeSeconds.Value;
                    Verbose = _verbose.Value;
                }

                ResolveCache();

                MethodInfo damage = AccessTools.Method(typeof(Character), "Damage", new[] { typeof(HitData) });
                if (damage != null)
                {
                    harmony.Patch(damage, postfix: new HarmonyMethod(typeof(RpNpcCombat), nameof(DamagePostfix)));
                    ManagerNPCRP.Instance?.Log.LogInfo("[RpNpcCombat] hook Character.Damage : represailles des gardes actives.");
                }
                else
                {
                    ManagerNPCRP.Instance?.Log.LogWarning("[RpNpcCombat] Character.Damage introuvable : represailles inactives.");
                }

                // Detampage virtuel : un garde provoque redevient un combattant.
                MethodInfo isTamed = AccessTools.Method(typeof(Character), "IsTamed", Type.EmptyTypes);
                if (isTamed != null)
                {
                    harmony.Patch(isTamed, prefix: new HarmonyMethod(typeof(RpNpcCombat), nameof(IsTamedPrefix)));
                    ManagerNPCRP.Instance?.Log.LogInfo("[RpNpcCombat] hook Character.IsTamed : detampage temporaire des gardes provoque.");
                }
                else
                {
                    ManagerNPCRP.Instance?.Log.LogWarning("[RpNpcCombat] Character.IsTamed introuvable : les gardes resteront tamables.");
                }
            }
            catch (Exception ex)
            {
                ManagerNPCRP.Instance?.Log.LogWarning("RpNpcCombat.Apply : " + ex.Message);
            }
        }

        private static void ResolveCache()
        {
            if (_cacheReady) return;
            _cacheReady = true;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            _setAlerted = AccessTools.Method(typeof(BaseAI), "SetAlerted", new[] { typeof(bool) });
            _setEmotion = FindMethod(typeof(VikingAI), "SetEmotion", flags, typeof(int));
            _setMovement = FindMethod(typeof(VikingAI), "SetMovement", flags, typeof(int));
            _setTarget = FindMethod(typeof(VikingAI), "SetTarget", flags, typeof(Character));
            _targetField = AccessTools.Field(typeof(VikingAI), "m_vikingTargetCreature");
        }

        private static MethodInfo FindMethod(Type type, string name, BindingFlags flags, Type parameter)
        {
            try
            {
                foreach (MethodInfo mi in type.GetMethods(flags))
                {
                    if (mi.Name != name) continue;
                    ParameterInfo[] ps = mi.GetParameters();
                    if (ps.Length == 1 && ps[0].ParameterType == parameter) return mi;
                }
            }
            catch { }
            return null;
        }

        // ------------------------------------------------------------------ detection d'une agression
        private static void DamagePostfix(Character __instance, HitData hit)
        {
            try
            {
                if (_enabled != null && !_enabled.Value) return;
                if (__instance == null || hit == null) return;
                Viking victim = __instance as Viking;
                if (victim == null) return;
                ZNetView vview = victim.GetComponent<ZNetView>();
                if (vview == null) return;
                ZDO vzdo = vview.GetZDO();
                if (vzdo == null || !RpNetKeys.IsRpNpc(vview)) return;

                Character aggressor = hit.GetAttacker();
                if (aggressor == null || aggressor == __instance) return;
                Player aggPlayer = aggressor as Player;
                bool aggIsRp = aggressor is Viking && RpNetKeys.IsRpNpc(aggressor.GetComponent<ZNetView>());
                if (aggPlayer == null && !aggIsRp) return;

                float radius = _radius != null ? _radius.Value : WitnessRadius;
                Vector3 center = __instance.transform.position;
                string aggName = aggPlayer != null ? aggPlayer.GetPlayerName() : ("NPC-" + RpIdOf(aggressor));

                // 1) le garde lui-meme : il se defend, quelle que soit l'allegence de l'agresseur
                if (RpNetKeys.IsGuardNpc(vzdo))
                    Provoke(victim, aggressor, aggName, "agression directe");

                // 2) les temoins : seulement si l'agresseur est d'une allegence etrangere
                List<Character> all = Character.GetAllCharacters();
                for (int i = 0; i < all.Count; i++)
                {
                    Character c = all[i];
                    if (c == null || c == __instance) continue;
                    Viking cv = c as Viking;
                    if (cv == null) continue;
                    if (Vector3.Distance(c.transform.position, center) > radius) continue;
                    ZNetView cvv = cv.GetComponent<ZNetView>();
                    if (cvv == null) continue;
                    ZDO czdo = cvv.GetZDO();
                    if (czdo == null || !RpNetKeys.IsRpNpc(cvv)) continue;
                    if (!RpNetKeys.IsGuardNpc(czdo)) continue;
                    if (!cvv.IsOwner()) continue;          // chaque proprietaire gere ses propres PNJ
                    if (!IsForeignAllegiance(aggressor, cv)) continue;
                    Provoke(cv, aggressor, aggName, "temoignage");
                }

                // 3) signal aux autres clients : leurs gardes a proximite de la victime
                NotifyRemoteWitnesses(vzdo.GetString(RpNetKeys.RpIdKey, ""), aggName);
            }
            catch (Exception ex)
            {
                ManagerNPCRP.Instance?.Log.LogWarning("[RpNpcCombat] DamagePostfix : " + ex.Message);
            }
        }

        /// <summary>
        /// Allegence etrangere ? (option B : simple comparaison de faction)
        /// L'allegence du joueur = la faction de sa carriere ; celle du garde = sa
        /// faction de reputation (repFaction si defini, sinon faction du clan).
        /// Deux factions differentes = allegence etrangere. Les gardes nomades
        /// (clan Itinerants) restent negres, comme le veut le mod.
        /// </summary>
        internal static bool IsForeignAllegiance(Character aggressor, Viking guard)
        {
            try
            {
                ManagerNPCRP.NpcDefinition guardNpc = ReputationManager.NpcOfViking(guard);
                if (guardNpc == null) return true;
                string gd = ReputationManager.RepFactionOf(guardNpc);
                if (string.IsNullOrEmpty(gd)) return true;

                Player aggPlayer = aggressor as Player;
                if (aggPlayer != null)
                {
                    string pf = PlayerFaction(aggPlayer);
                    if (string.IsNullOrEmpty(pf)) return true;   // carriere inconnue : etranger
                    if (string.Equals(guardNpc.clan, "Itinerants", StringComparison.OrdinalIgnoreCase)) return false;
                    return !string.Equals(pf, gd, StringComparison.OrdinalIgnoreCase);
                }

                // agresseur PNJ : faction de reputation differente
                Viking aggViking = aggressor as Viking;
                if (aggViking == null) return true;
                ManagerNPCRP.NpcDefinition aggNpc = ReputationManager.NpcOfViking(aggViking);
                if (aggNpc == null) return true;
                string ag = ReputationManager.RepFactionOf(aggNpc);
                if (string.IsNullOrEmpty(ag)) return true;
                return !string.Equals(ag, gd, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return true;
            }
        }

        /// <summary>Faction (= allegence) de la carriere du joueur.</summary>
        private static string PlayerFaction(Player p)
        {
            try
            {
                string career = ReputationManager.CareerOfPlayer(p);
                if (string.IsNullOrEmpty(career)) return "";
                ManagerNPCRP.NpcDatabase db = ManagerNPCRP.Instance != null ? ManagerNPCRP.Instance.Database : null;
                if (db == null) return "";
                CareerDefinition cd;
                if (db.careers.TryGetValue(career, out cd) && cd != null)
                    return cd.faction ?? "";
                return "";
            }
            catch
            {
                return "";
            }
        }

        // ------------------------------------------------------------------ provocation
        private static void Provoke(Viking guard, Character aggressor, string aggressorName, string reason)
        {
            int id = guard.GetInstanceID();
            Provocation p;
            if (!Provoked.TryGetValue(id, out p))
            {
                p = new Provocation { Guard = guard };
                Provoked[id] = p;
            }
            p.Aggressor = aggressor;
            p.Until = Time.time + (_provokeSeconds != null ? _provokeSeconds.Value : ProvokeSeconds);
            p.AggressorName = aggressorName;
            p.Reason = reason;
            p.NextAssert = 0f;
            p.Ai = guard.GetComponent<BaseAI>();
            p.VikingAi = guard.GetComponent<VikingAI>();

            AssertPosture(p, true);

            if (_verbose != null && _verbose.Value)
            {
                string diag = "";
                try
                {
                    if (p.Ai != null)
                        diag = " aggravatable=" + p.Ai.IsAggravatable() + " aggrave=" + p.Ai.IsAggravated();
                }
                catch { }
                ManagerNPCRP.Instance?.Log.LogInfo(
                    "[RpNpcCombat] garde provoque : " + guard.name + " (" + reason + "), agresseur=" + aggressorName + diag);
            }
        }

        // Posture de combat : agressive, alerte, aggravee, et cible forcee.
        private static void AssertPosture(Provocation p, bool forceTarget)
        {
            if (p == null || p.Guard == null) return;
            try
            {
                if (p.Ai != null)
                {
                    try { p.Ai.SetAggravated(true, BaseAI.AggravatedReason.Damage); } catch { }
                    try { if (_setAlerted != null) _setAlerted.Invoke(p.Ai, new object[] { true }); } catch { }
                }
                if (p.VikingAi != null)
                {
                    // Emotion.Aggressive = 0, Movement.Patrol = 0
                    try { if (_setEmotion != null) _setEmotion.Invoke(p.VikingAi, new object[] { 0 }); } catch { }
                    try { if (_setMovement != null) _setMovement.Invoke(p.VikingAi, new object[] { 0 }); } catch { }
                    if (forceTarget && p.Aggressor != null && _setTarget != null)
                    {
                        bool same = false;
                        try
                        {
                            if (_targetField != null)
                            {
                                object cur = _targetField.GetValue(p.VikingAi);
                                same = cur != null && ReferenceEquals(cur, p.Aggressor);
                            }
                        }
                        catch { }
                        if (!same)
                        {
                            // SetTarget exige une cible vide : on vide d'abord.
                            try { _setTarget.Invoke(p.VikingAi, new object[] { null }); } catch { }
                            try { _setTarget.Invoke(p.VikingAi, new object[] { p.Aggressor }); } catch { }
                        }
                    }
                }
            }
            catch { }
        }

        // ------------------------------------------------------------------ resolution d'hostilite (par joueur)
        /// <summary>
        /// Verdict pour BaseAI.IsEnemy quand un garde est provoque :
        ///   -1 = sans objet, 0 = ennemi (true), 1 = explicitement non ennemi (false).
        /// </summary>
        internal static int ResolveEnemy(Character a, Character b)
        {
            if (Provoked.Count == 0) return -1;
            Provocation p;
            Viking guard;
            Player player;
            Character other;

            Viking va = a as Viking;
            if (va != null && Provoked.TryGetValue(va.GetInstanceID(), out p) && b is Player)
            {
                guard = va; player = (Player)b; other = b;
            }
            else
            {
                Viking vb = b as Viking;
                if (vb != null && Provoked.TryGetValue(vb.GetInstanceID(), out p) && a is Player)
                {
                    guard = vb; player = (Player)a; other = a;
                }
                else return -1;
            }

            // l'agresseur direct : ennemi, meme de la propre allegence du garde
            if (p.Aggressor != null && p.Aggressor == other) return 0;
            // sinon : allegence etrangere -> ennemi, allies -> ignores
            if (player != null && IsForeignAllegiance(player, guard)) return 0;
            return 1;
        }

        // ------------------------------------------------------------------ detampage virtuel
        private static bool IsTamedPrefix(Character __instance, ref bool __result)
        {
            if (Provoked.Count == 0) return true;
            Provocation p;
            if (!Provoked.TryGetValue(__instance.GetInstanceID(), out p)) return true;
            if (Time.time > p.Until) return true;
            __result = false;
            return false;
        }

        // ------------------------------------------------------------------ maintenance (appelee depuis ManagerNPCRP.Update)
        internal static void Tick()
        {
            if (Provoked.Count == 0) return;
            float now = Time.time;

            if (now >= _nextPlayerScan)
            {
                _nextPlayerScan = now + 1f;
                UpdatePlayerPos();
            }

            List<int> expired = null;
            foreach (KeyValuePair<int, Provocation> kv in Provoked)
            {
                Provocation p = kv.Value;
                if (p.Guard == null) { (expired ??= new List<int>()).Add(kv.Key); continue; }
                if (now > p.Until)
                {
                    (expired ??= new List<int>()).Add(kv.Key);
                    RestorePosture(p.Guard);
                    continue;
                }
                bool near = _playerKnown && Vector3.Distance(p.Guard.transform.position, _playerPos) < 80f;
                if (now < p.NextAssert) continue;
                p.NextAssert = now + (near ? 0.25f : 2f);
                AssertPosture(p, near);
            }
            if (expired != null)
            {
                for (int i = 0; i < expired.Count; i++) Provoked.Remove(expired[i]);
            }
        }

        private static void UpdatePlayerPos()
        {
            _playerKnown = false;
            try
            {
                List<Player> players = Player.GetAllPlayers();
                if (players == null) return;
                float best = float.MaxValue;
                for (int i = 0; i < players.Count; i++)
                {
                    Player p = players[i];
                    if (p == null) continue;
                    Vector3 pos = p.transform.position;
                    float d = _playerKnown ? (pos - _playerPos).sqrMagnitude : 0f;
                    if (!_playerKnown || d < best) { best = d; _playerPos = pos; _playerKnown = true; }
                }
            }
            catch { }
        }

        private static void RestorePosture(Viking guard)
        {
            try { ManagerNPCRP.Instance?.RestoreGuardPosture(guard); } catch { }
        }

        // ------------------------------------------------------------------ RPC inter-clients
        private static void NotifyRemoteWitnesses(string victimId, string aggressor)
        {
            try
            {
                if (ZRoutedRpc.instance == null || string.IsNullOrEmpty(victimId)) return;
                RegisterRpc();
                ZRoutedRpc.instance.InvokeRoutedRPC(ZRoutedRpc.Everybody, "RP_Provoke", victimId, aggressor);
            }
            catch (Exception ex)
            {
                ManagerNPCRP.Instance?.Log.LogWarning("[RpNpcCombat] RPC : " + ex.Message);
            }
        }

        private static void RegisterRpc()
        {
            if (_rpcRegistered) return;
            try
            {
                ZRoutedRpc.instance.Register<string, string>("RP_Provoke", RpcProvoke);
                _rpcRegistered = true;
            }
            catch (Exception ex)
            {
                ManagerNPCRP.Instance?.Log.LogWarning("[RpNpcCombat] Register RPC : " + ex.Message);
            }
        }

        private static void RpcProvoke(long sender, string npcId, string aggressor)
        {
            try
            {
                if (string.IsNullOrEmpty(npcId)) return;
                List<Character> all = Character.GetAllCharacters();
                Vector3 center = Vector3.zero;
                bool found = false;
                for (int i = 0; i < all.Count && !found; i++)
                {
                    Character c = all[i];
                    Viking v = c as Viking;
                    if (v == null) continue;
                    ZNetView nv = v.GetComponent<ZNetView>();
                    if (nv == null) continue;
                    ZDO zdo = nv.GetZDO();
                    if (zdo == null) continue;
                    if (!string.Equals(zdo.GetString(RpNetKeys.RpIdKey, ""), npcId, StringComparison.OrdinalIgnoreCase)) continue;
                    center = c.transform.position;
                    found = true;
                }
                if (!found) return;

                float radius = _radius != null ? _radius.Value : WitnessRadius;
                for (int i = 0; i < all.Count; i++)
                {
                    Character c = all[i];
                    Viking v = c as Viking;
                    if (v == null) continue;
                    if (Vector3.Distance(c.transform.position, center) > radius) continue;
                    ZNetView nv = v.GetComponent<ZNetView>();
                    if (nv == null || !nv.IsOwner()) continue;
                    ZDO zdo = nv.GetZDO();
                    if (zdo == null || !RpNetKeys.IsRpNpc(nv)) continue;
                    if (!RpNetKeys.IsGuardNpc(zdo)) continue;
                    Provoke(v, null, aggressor, "temoignage (distant)");
                }
            }
            catch (Exception ex)
            {
                ManagerNPCRP.Instance?.Log.LogWarning("[RpNpcCombat] RpcProvoke : " + ex.Message);
            }
        }

        // ------------------------------------------------------------------ helpers
        internal static bool IsProvoked(Viking v)
        {
            if (v == null) return false;
            Provocation p;
            if (!Provoked.TryGetValue(v.GetInstanceID(), out p)) return false;
            return Time.time <= p.Until;
        }

        internal static bool IsProvoked(Character c)
        {
            Viking v = c as Viking;
            return v != null && IsProvoked(v);
        }

        private static string RpIdOf(Character c)
        {
            ZNetView nv = c.GetComponent<ZNetView>();
            if (nv == null) return "";
            ZDO zdo = nv.GetZDO();
            return zdo != null ? zdo.GetString(RpNetKeys.RpIdKey, "") : "";
        }
    }
}
