using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Norsemen;
using UnityEngine;
using BepInEx.Configuration;

namespace NorsemanNpcRp
{
    /// <summary>
    /// Comportement ambiant des PNJ RP.
    ///
    /// Trois manques corrigés ici :
    ///   1) la plupart des PNJ restaient figés sur leur point de spawn ("troncs") :
    ///      l'errance native de Norsemen passe par BaseAI.MoveTo -> FindPath, et le
    ///      navmesh ne couvre pas les plateformes baties par le joueur dans les
    ///      villes -> MoveTo echoue -> StopMoving -> le PNJ ne bouge plus jamais.
    ///      On pilote donc une marche locale (quelques metres autour du spawn),
    ///      uniquement quand le PNJ est vraiment inactif, pour ne pas entrer en
    ///      conflit avec le travail ou la patrouille de LivingNorsemen.
    ///   2) aucun PNJ ne se tournait vers le joueur quand on lui parlait.
    ///   3) les PNJ neAGNent pas les escaliers des villes : l'agent de navigation
    ///      grimpe de ~0,3 m, une marche le bloque. On rejoue alors le composant
    ///      AutoJumpLedge (absent des villes) via Character.OnAutoJump.
    ///
    /// Point d'accroche : le jeu execute l'IA des creatures via
    /// MonoUpdaters.FixedUpdate -> MonoUpdatersExtra.UpdateAI -> IUpdateAI.UpdateAI.
    /// Norsemen implemente cette interface via Norsemen.VikingAI.UpdateAI(float).
    /// On patche cette methode (postfix) : on pilote le PNJ juste apres que son
    /// IA ait fini, donc notre direction de deplacement n'est pas ecrasee.
    /// </summary>
    internal static class RpNpcAmbient
    {
        // ------------------------------------------------------------------ reglages
        internal static bool Enabled = true;
        internal static float WanderRadius = 6.5f;      // rayon d'errance autour du spawn
        internal static float PlayerRange = 45f;        // distance joueur max pour animer un PNJ
        internal static float FaceSeconds = 2.5f;       // duree du facing vers le joueur
        internal static float WalkScale = 0.55f;        // vitesse de marche (fraction de la vitesse max)
        internal static float EscortScale = 0.95f;      // vitesse de marche en escorte
        internal static float ArriveDistance = 1.4f;    // distance d'arrivee
        internal static float IdleMin = 3.5f;           // temps d'attente avant le prochain deplacement
        internal static float IdleMax = 9f;
        internal static float TakeOverDelay = 1.2f;     // temps d'inactivite avant de prendre la main
        internal static float StuckDelay = 2.0f;        // temps de blocage avant de reprendre la main
        internal static float GiveUpTime = 8f;          // abandon d'une cible de marche trop longue
        internal static float StairMin = 0.25f;         // hauteur de marche franchissable
        internal static float StairMax = 1.7f;
        internal static float StairUpVel = 4.6f;        // vitesse verticale du saut (AutoJumpLedge)
        internal static float StairForwardVel = 1.7f;   // vitesse horizontale du saut
        internal static float StepDownUpVel = 3.8f;     // petit saut vers l'avant pour descendre une marche
        internal static float StepDownForwardVel = 1.5f;
        internal static bool Verbose = false;

        private static int _solidMask = -1;
        private static readonly Dictionary<BaseAI, Entry> ByAi = new Dictionary<BaseAI, Entry>();
        private static Type _livingType;
        private static PropertyInfo _livingCommand;
        private static PropertyInfo _livingPatrol;
        private static PropertyInfo _livingHome;
        private static PropertyInfo _livingWork;
        private static bool _livingChecked;

        // ------------------------------------------------------------------ diagnostics
        private static float _nextReport;

        // ------------------------------------------------------------------ etat d'un PNJ
        private sealed class Entry
        {
            public BaseAI ai;
            public Character character;
            public ZNetView view;
            public string id;
            public Vector3 anchor;          // point de spawn (ancre de l'errance)
            public bool isStatic;
            public Vector3 target;
            public bool hasTarget;
            public float nextDecision;
            public float nextCheck;
            public float lastCheck;
            public float idleFor;           // temps sans mouvement reel
            public bool driving;            // nous pilotons le PNJ (on ecrase m_moveDir)
            public float driveSince;        // depuis quand on pilote
            public Vector3 faceTarget;
            public float faceUntil;
            public float stuckFor;
            public float ignoreLivingUntil;  // apres un echec, on errre au lieu de retenter la meme cible
            public Vector3 lastPos;
            public float detourUntil;
            public float detourAngle;
            public Player escort;
            public object living;          // composant LivingNorsemen (reflexion)
            public bool livingChecked;
        }

        // ------------------------------------------------------------------ API publique
        /// <summary>Enregistre un PNJ RP (appele par ApplyToViking).</summary>
        internal static void Register(Viking viking, ManagerNPCRP.NpcDefinition npc)
        {
            if (viking == null || npc == null) return;
            try
            {
                BaseAI ai = viking.GetComponent<BaseAI>();
                if (ai == null) return;
                if (ByAi.ContainsKey(ai)) return;
                ZNetView view = viking.GetComponent<ZNetView>();
                if (view == null) return;

                ManagerNPCRP.SpawnPosition spawn = npc.locations != null ? npc.locations.spawn : null;
                Entry e = new Entry
                {
                    ai = ai,
                    character = viking,
                    view = view,
                    id = npc.identity != null ? npc.identity.name : "",
                    isStatic = npc.behavior != null && npc.behavior.isStatic,
                };
                e.anchor = spawn != null && spawn.enabled
                    ? new Vector3(spawn.x, spawn.y, spawn.z)
                    : viking.transform.position;
                // la position reelle prime : le plugin peut avoir deplace le PNJ
                // (relocalisation sur un sol valide) apres le spawn de la base.
                if (viking.transform.position.sqrMagnitude > 1f)
                    e.anchor = viking.transform.position;
                e.lastPos = viking.transform.position;
                e.lastCheck = Time.time;
                ByAi[ai] = e;
                Report();
            }
            catch (Exception ex)
            {
                ManagerNPCRP.Instance?.Log.LogWarning("[RpNpcAmbient] register failed: " + ex.Message);
            }
        }

        /// <summary>Oriente le PNJ vers un point du monde (conversation).</summary>
        internal static void FaceTowards(Viking viking, Vector3 worldPos, float seconds)
        {
            if (viking == null) return;
            // effet immediat : meme si le PNJ n'est pas encore enregistre,
            // on veut qu'il tourne la tete vers le joueur tout de suite.
            Vector3 d = worldPos - viking.transform.position;
            d.y = 0f;
            if (d.sqrMagnitude < 0.09f) return;
            viking.SetLookDir(d.normalized);

            BaseAI ai = viking.GetComponent<BaseAI>();
            if (ai == null) return;
            Entry e;
            if (!ByAi.TryGetValue(ai, out e)) return;
            e.faceTarget = worldPos;
            e.faceUntil = Time.time + (seconds <= 0f ? FaceSeconds : seconds);
        }

        /// <summary>Oriente le PNJ vers un joueur (conversation).</summary>
        internal static void FacePlayer(Viking viking, Player player, float seconds)
        {
            if (viking == null || player == null) return;
            FaceTowards(viking, player.transform.position, seconds);
        }

        /// <summary>Met le PNJ en mode escorte (suit le joueur) ou l'enleve.</summary>
        internal static void SetEscort(Viking viking, Player player)
        {
            if (viking == null) return;
            BaseAI ai = viking.GetComponent<BaseAI>();
            if (ai == null) return;
            Entry e;
            if (!ByAi.TryGetValue(ai, out e)) return;
            e.escort = player;
            if (player != null)
            {
                e.driving = false;
                e.idleFor = 0f;
                e.stuckFor = 0f;
                e.faceUntil = Time.time + FaceSeconds;
                e.faceTarget = player.transform.position;
            }
        }

        // ------------------------------------------------------------------ installation
        internal static void Apply(Harmony harmony, ConfigFile config)
        {
            try
            {
                if (config != null)
                {
                    Enabled = config.Bind("Ambient", "Enabled", true,
                        "Ambient behaviour of the RP NPCs (small wander around their spawn point, facing the player when spoken to, stairs).").Value;
                    WanderRadius = config.Bind("Ambient", "WanderRadius", 6.5f,
                        "Radius (m) of the small wander around the NPC spawn point.").Value;
                    PlayerRange = config.Bind("Ambient", "PlayerRange", 45f,
                        "Maximum distance (m) to a player for an NPC to keep moving.").Value;
                    FaceSeconds = config.Bind("Ambient", "FaceSeconds", 2.5f,
                        "How long (s) the NPC keeps facing the player after a conversation.").Value;
                    StairUpVel = config.Bind("Ambient", "StairUpVel", 4.6f,
                        "Vertical speed of the automatic step-up used on stairs.").Value;
                    StairForwardVel = config.Bind("Ambient", "StairForwardVel", 1.7f,
                        "Forward speed of the automatic step-up used on stairs.").Value;
                    StepDownUpVel = config.Bind("Ambient", "StepDownUpVel", 3.8f,
                        "Vertical speed of the small hop used to go down a stair.").Value;
                    StepDownForwardVel = config.Bind("Ambient", "StepDownForwardVel", 1.5f,
                        "Forward speed of the small hop used to go down a stair.").Value;
                }

                // 1) point d'accroche ideal : l'IA de Norsemen elle-meme.
                MethodInfo updateAi = AccessTools.Method(typeof(VikingAI), "UpdateAI", new[] { typeof(float) });
                if (updateAi != null)
                {
                    harmony.Patch(updateAi, postfix: new HarmonyMethod(typeof(RpNpcAmbient), nameof(PostfixVikingAI)));
                    ManagerNPCRP.Instance?.Log.LogInfo(
                        "[RpNpcAmbient] patch sur VikingAI.UpdateAI : ambiance active (errance, facing, escaliers).");
                    LogSettings();
                    return;
                }

                // 2) secours : le distributeur d'IA du jeu (tourne une fois par frame).
                Type updaters = AccessTools.TypeByName("MonoUpdaters");
                MethodInfo fixedUpdate = updaters != null
                    ? AccessTools.Method(updaters, "FixedUpdate")
                    : null;
                if (fixedUpdate != null)
                {
                    harmony.Patch(fixedUpdate, postfix: new HarmonyMethod(typeof(RpNpcAmbient), nameof(PostfixGlobal)));
                    ManagerNPCRP.Instance?.Log.LogInfo(
                        "[RpNpcAmbient] patch sur MonoUpdaters.FixedUpdate : ambiance active.");
                    return;
                }

                // 3) dernier recours : la methode d'IA de la classe de base du jeu.
                MethodInfo baseAi = AccessTools.Method(typeof(BaseAI), "UpdateAI", new[] { typeof(float) });
                if (baseAi != null)
                {
                    harmony.Patch(baseAi, postfix: new HarmonyMethod(typeof(RpNpcAmbient), nameof(PostfixBaseAI)));
                    ManagerNPCRP.Instance?.Log.LogInfo(
                        "[RpNpcAmbient] patch sur BaseAI.UpdateAI : ambiance active.");
                    return;
                }

                ManagerNPCRP.Instance?.Log.LogWarning(
                    "[RpNpcAmbient] aucun point d'accroche pour l'IA trouve : ambiance des PNJ desactivee.");
            }
            catch (Exception ex)
            {
                ManagerNPCRP.Instance?.Log.LogError("[RpNpcAmbient] apply failed: " + ex);
            }
        }

        // ------------------------------------------------------------------ ticks Harmony
        private static void PostfixVikingAI(VikingAI __instance)
        {
            if (__instance == null) return;
            Entry e;
            if (!ByAi.TryGetValue(__instance, out e)) return;
            Drive(e, Time.fixedDeltaTime);
        }

        private static void PostfixBaseAI(BaseAI __instance)
        {
            if (__instance == null) return;
            Entry e;
            if (!ByAi.TryGetValue(__instance, out e)) return;
            Drive(e, Time.fixedDeltaTime);
        }

        private static void PostfixGlobal()
        {
            if (ByAi.Count == 0) return;
            float dt = Time.fixedDeltaTime;
            foreach (KeyValuePair<BaseAI, Entry> kv in ByAi)
                Drive(kv.Value, dt);
        }

        // ------------------------------------------------------------------ boucle de conduite
        private static void Drive(Entry e, float dt)
        {
            if (!Enabled) return;
            Character ch = e.character;
            if (ch == null) return;
            ZNetView view = e.view;
            if (view == null) return;
            if (!view.IsValid())
            {
                ByAi.Remove(e.ai);
                return;
            }
            if (!view.IsOwner()) return;
            if (ch.IsDead()) return;

            // facing : prioritaire, le PNJ regarde le joueur pendant la conversation
            if (Time.time < e.faceUntil)
            {
                ApplyFacing(e);
                if (!e.driving) return;
            }

            // escorte : le PNJ doit suivre le joueur, meme si le navmesh n'a pas de chemin
            if (e.escort != null)
            {
                DriveEscort(e, dt);
                return;
            }
            if (e.driving)
            {
                DriveTo(e, e.target, dt, WalkScale);
                return;
            }

            float now = Time.time;
            if (now < e.nextCheck) return;
            float elapsed = now - e.lastCheck;
            if (elapsed <= 0f) elapsed = 0.25f;
            e.lastCheck = now;
            e.nextCheck = now + 0.25f;

            Vector3 pos = ch.transform.position;
            bool moved = (pos - e.lastPos).sqrMagnitude > 0.0004f;   // ~2 cm

            if (moved)
            {
                // l'IA native conduit le PNJ : il avance, il n'est donc pas bloque.
                // (WatchStuck compare la position a lastPos : l'appeler ici verrait un
                //  deplacement nul et ferait croire a un blocage.)
                e.idleFor = 0f;
                e.lastPos = pos;
                e.stuckFor = 0f;
                Report();
                return;
            }

            // immobile
            e.idleFor += elapsed;
            // si le PNJ a ete deplace (relocalisation), on recale l'ancre d'errance
            Vector3 anchorDelta = pos - e.anchor;
            anchorDelta.y = 0f;
            if (anchorDelta.sqrMagnitude > 625f) e.anchor = pos;
            if (!PlayerNear(e)) { Report(); return; }   // pas de joueur nearby : on econisifie
            if (e.isStatic) { Report(); return; }
            if (e.ai != null && e.ai.IsAlerted()) { Report(); return; }

            // LivingNorsemen pilote deja le PNJ (travail, patrouille, retour) :
            // on ne s'interpose que si la destination est connue et que le PNJ
            // n'arrive pas a y aller (escalier, plate-forme sans navmesh).
            Vector3 livingTarget;
            if (Time.time > e.ignoreLivingUntil && TryGetLivingTarget(e, out livingTarget))
            {
                e.stuckFor += elapsed;
                if (e.stuckFor >= StuckDelay)
                {
                    e.driving = true;
                    e.driveSince = Time.time;
                    e.target = livingTarget;
                    e.stuckFor = 0f;
                }
                Report();
                return;
            }

            if (e.idleFor < TakeOverDelay) { Report(); return; }
            if (now < e.nextDecision) { Report(); return; }

            // le PNJ est fige : on lui donne une petite routine autour de son spawn
            e.hasTarget = true;
            e.target = PickWanderTarget(e);
            e.driving = true;
            e.driveSince = Time.time;
            e.idleFor = 0f;
            e.stuckFor = 0f;
            e.nextDecision = now + 2.5f;
            Report();
        }

        /// <summary>Pilote le PNJ vers une cible (appele a chaque tick de l'IA).</summary>
        private static void DriveTo(Entry e, Vector3 target, float dt, float speedScale)
        {
            Character ch = e.character;
            if (ch == null) return;
            Vector3 pos = ch.transform.position;
            Vector3 to = target - pos;
            to.y = 0f;
            float d = to.magnitude;
            if (d < ArriveDistance)
            {
                StopDriving(e);
                return;
            }
            if (Time.time - e.driveSince > GiveUpTime)
            {
                // la cible est hors d'atteinte (mur, vide, autre niveau) :
                // on cesse de la retenter et on laisse le PNJ errer un moment.
                StopDriving(e);
                e.ignoreLivingUntil = Time.time + 15f;
                e.nextDecision = Time.time + 1.5f;
                return;
            }
            Vector3 dir = to / d;
            if (!SafeGround(pos, dir))
            {
                // bord de falaise : on renonce et on repartira plus tard
                StopDriving(e);
                e.nextDecision = Time.time + 1.5f;
                return;
            }
            ch.SetMoveDir(dir * speedScale);
            ch.SetLookDir(dir);
            WatchStuck(e, pos, dt, ch.GetMoveDir());
        }

        private static void StopDriving(Entry e)
        {
            e.driving = false;
            e.hasTarget = false;
            e.nextDecision = Time.time + UnityEngine.Random.Range(IdleMin, IdleMax);
            if (e.character != null) e.character.SetMoveDir(Vector3.zero);
        }

        /// <summary>Escorte : le PNJ suit le joueur, y compris s'il n'y a pas de chemin.</summary>
        private static void DriveEscort(Entry e, float dt)
        {
            Player p = e.escort;
            Character ch = e.character;
            if (ch == null) return;
            if (p == null || p.IsDead())
            {
                e.escort = null;
                e.driving = false;
                return;
            }
            Vector3 pos = ch.transform.position;
            Vector3 to = p.transform.position - pos;
            to.y = 0f;
            float d = to.magnitude;
            Vector3 dir = d > 0.001f ? to / d : Vector3.zero;

            if (d < 2.4f)
            {
                // a cote du joueur : on s'arrete mais on le regarde
                ch.SetMoveDir(Vector3.zero);
                ch.SetLookDir(dir);
                e.faceTarget = p.transform.position;
                e.faceUntil = Time.time + 0.5f;
                e.stuckFor = 0f;
                e.lastPos = pos;
                return;
            }

            // Le follow natif (Norsemen) passe par le navmesh : il marche quand il a
            // un chemin. On le laisse faire, et on ne prend la main que s'il
            // n'avance plus (escalier, base du joueur, passage bloque).
            if ((pos - e.lastPos).sqrMagnitude > 0.0016f)
            {
                e.lastPos = pos;
                e.stuckFor = 0f;
                ch.SetLookDir(dir);
                return;
            }
            e.stuckFor += dt;
            if (e.stuckFor < 0.6f) return;

            // aucun chemin (escalier, base du joueur...) : on prend la main en direct
            Vector3 steer = dir;
            if (Time.time < e.detourUntil)
            {
                steer = Quaternion.Euler(0f, e.detourAngle, 0f) * dir;
            }
            ch.SetMoveDir(steer * EscortScale);
            ch.SetLookDir(steer);
            WatchStuck(e, pos, dt, steer);
        }

        // ------------------------------------------------------------------ outils
        private static void ApplyFacing(Entry e)
        {
            Character ch = e.character;
            if (ch == null) return;
            Vector3 d = e.faceTarget - ch.transform.position;
            d.y = 0f;
            if (d.sqrMagnitude < 0.09f) return;
            ch.SetLookDir(d.normalized);
        }

        /// <summary>Detecte le blocage et tente de franchir la marche (AutoJumpLedge maison).</summary>
        private static void WatchStuck(Entry e, Vector3 pos, float dt, Vector3 moveDir)
        {
            Character ch = e.character;
            if (ch == null) return;
            if (moveDir.sqrMagnitude < 0.05f)
            {
                e.stuckFor = 0f;
                e.lastPos = pos;
                return;
            }
            if ((pos - e.lastPos).sqrMagnitude < 0.0016f) e.stuckFor += dt;   // < 4 cm
            else
            {
                e.stuckFor = 0f;
                e.lastPos = pos;
                return;
            }
            if (e.stuckFor < 0.35f) return;

            if (TryStepUp(ch, moveDir))
            {
                e.stuckFor = 0f;
                e.lastPos = pos;
                return;
            }
            if (TryStepDown(ch, moveDir))
            {
                e.stuckFor = 0f;
                e.lastPos = pos;
                return;
            }
            // pas une marche : on essaie de contourner (escorte)
            if (e.escort != null && e.stuckFor > 1.2f)
            {
                e.detourAngle = e.detourAngle > 0f ? -55f : 55f;
                e.detourUntil = Time.time + 1.4f;
                e.stuckFor = 0.6f;
            }
        }

        /// <summary>
        /// Franchit une marche devant le PNJ. Le jeu n'a pas d'API escalier :
        /// AutoJumpLedge (present seulement sur goblin_stepladder et Ashland_Steepstair)
        /// fait exactement ca via Character.OnAutoJump. On rejoue le meme appel :
        /// une marche devant + un espace libre au-dessus = un saut.
        /// </summary>
        private static bool TryStepUp(Character ch, Vector3 moveDir)
        {
            Vector3 fwd = new Vector3(moveDir.x, 0f, moveDir.z);
            if (fwd.sqrMagnitude < 0.01f) return false;
            fwd.Normalize();
            Vector3 pos = ch.transform.position;
            int mask = SolidMask();
            RaycastHit hit;
            if (!Physics.Raycast(pos + Vector3.up * 0.85f, fwd, out hit, 0.85f, mask)) return false;
            if (hit.normal.y > 0.6f) return false;                    // ce n'est pas un obstacle vertical
            RaycastHit top;
            if (!Physics.Raycast(hit.point + Vector3.up * 2.5f, Vector3.down, out top, 4f, mask)) return false;
            float rise = top.point.y - pos.y;
            if (rise < StairMin || rise > StairMax) return false;      // trop bas (marche) ou trop haut (mur)
            if (Physics.CheckSphere(top.point + Vector3.up * 1.0f, 0.35f, mask)) return false;  // pas de place
            if (!ch.IsOnGround()) return false;
            ch.OnAutoJump(fwd, StairUpVel, StairForwardVel);
            if (Verbose)
                ManagerNPCRP.Instance?.Log.LogInfo("[RpNpcAmbient] step-up " + rise.ToString("0.00") + " m");
            return true;
        }

        /// <summary>
        /// Descend une marche. La capsule du PNJ est bloquee par la face verticale
        /// de la marche (Valheim n'a pas de step offset) : on fait donc un petit saut
        /// vers l'avant avec une vitesse verticale positive, ce qui degage le bord
        /// de la marche et laisse le PNJ retomber sur la marche du dessous.
        /// </summary>
        private static bool TryStepDown(Character ch, Vector3 moveDir)
        {
            Vector3 fwd = new Vector3(moveDir.x, 0f, moveDir.z);
            if (fwd.sqrMagnitude < 0.01f) return false;
            fwd.Normalize();
            Vector3 pos = ch.transform.position;
            int mask = SolidMask();

            // un mur devant ? alors ce n'est pas une marche descendante
            RaycastHit wall;
            if (Physics.Raycast(pos + Vector3.up * 0.9f, fwd, out wall, 1.2f, mask) && wall.normal.y <= 0.6f)
                return false;

            // sol plus bas devant ?
            RaycastHit ground;
            Vector3 probe = pos + fwd * 0.85f + Vector3.up * 0.15f;
            if (!Physics.Raycast(probe, Vector3.down, out ground, 3.0f, mask)) return false;
            float drop = pos.y - ground.point.y;
            if (drop < StairMin || drop > 1.6f) return false;   // pas une marche, ou un vrai precipice
            if (!ch.IsOnGround()) return false;

            ch.OnAutoJump(fwd, StepDownUpVel, StepDownForwardVel);
            if (Verbose)
                ManagerNPCRP.Instance?.Log.LogInfo("[RpNpcAmbient] step-down " + drop.ToString("0.00") + " m");
            return true;
        }

        /// <summary>Empêche de marcher dans le vide.</summary>
        private static bool SafeGround(Vector3 pos, Vector3 dir)
        {
            Vector3 probe = pos + dir * 1.6f;
            float h;
            if (ZoneSystem.instance != null && ZoneSystem.instance.GetSolidHeight(probe, out h))
                return pos.y - h < 2.5f;
            return true;
        }

        private static Vector3 PickWanderTarget(Entry e)
        {
            // On reste sur la meme plateforme que le spawn : sinon le PNJ marche
            // dans le vide (ou plonge d'une tour) pour rejoindre une cible.
            float anchorY = e.anchor.y;
            for (int i = 0; i < 6; i++)
            {
                float ang = UnityEngine.Random.value * Mathf.PI * 2f;
                float r = Mathf.Sqrt(UnityEngine.Random.value) * WanderRadius;
                Vector3 p = e.anchor + new Vector3(Mathf.Cos(ang) * r, 0f, Mathf.Sin(ang) * r);
                float h;
                if (ZoneSystem.instance != null && ZoneSystem.instance.GetSolidHeight(p, out h))
                {
                    if (Mathf.Abs(h - anchorY) > 1.5f) continue;   // autre niveau : on refuse
                    p.y = h;
                }
                return p;
            }
            return e.anchor;
        }

        private static bool PlayerNear(Entry e)
        {
            if (e.character == null) return false;
            Vector3 pos = e.character.transform.position;
            float range = PlayerRange * PlayerRange;
            List<Player> players = Player.GetAllPlayers();
            if (players == null) return false;
            for (int i = 0; i < players.Count; i++)
            {
                Player p = players[i];
                if (p == null || p.IsDead()) continue;
                if ((p.transform.position - pos).sqrMagnitude <= range) return true;
            }
            return false;
        }

        // ------------------------------------------------------------- LivingNorsemen
        /// <summary>
        /// Destination reelle du PNJ pilote par LivingNorsemen, quand elle est connue
        /// (patrouille, retour au foyer, aller au travail). Les autres commandes
        /// (Stay, DepositXxx, ...) n'ont pas de position : on les ignore et on laisse
        /// le PNJ errer, sinon il resterait fige pour toujours.
        /// </summary>
        private static bool TryGetLivingTarget(Entry e, out Vector3 target)
        {
            target = Vector3.zero;
            if (!InitLiving()) return false;
            try
            {
                if (!e.livingChecked)
                {
                    e.livingChecked = true;
                    e.living = e.character.GetComponent(_livingType);
                }
                if (e.living == null) return false;
                object cmd = _livingCommand.GetValue(e.living, null);
                string name = cmd == null ? "None" : cmd.ToString();
                PropertyInfo pi = null;
                if (string.Equals(name, "PatrolRoute", StringComparison.Ordinal)) pi = _livingPatrol;
                else if (string.Equals(name, "GoHome", StringComparison.Ordinal)) pi = _livingHome;
                else if (string.Equals(name, "GoToWork", StringComparison.Ordinal)) pi = _livingWork;
                if (pi == null) return false;
                object v = pi.GetValue(e.living, null);
                if (!(v is Vector3)) return false;
                target = (Vector3)v;
                return true;
            }
            catch { return false; }
        }

        private static bool InitLiving()
        {
            if (_livingChecked) return _livingType != null;
            _livingChecked = true;
            try
            {
                _livingType = AccessTools.TypeByName("LivingNorsemen.LivingNorseman");
                if (_livingType == null) return false;
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                _livingCommand = _livingType.GetProperty("CurrentCommand", flags);
                _livingPatrol = _livingType.GetProperty("PatrolPointB", flags);
                _livingHome = _livingType.GetProperty("HomePosition", flags);
                _livingWork = _livingType.GetProperty("WorkPosition", flags);
                return true;
            }
            catch
            {
                _livingType = null;
                return false;
            }
        }

        private static int SolidMask()
        {
            if (_solidMask < 0)
            {
                _solidMask = LayerMask.GetMask(new string[]
                {
                    "Default", "static_solid", "Default_small", "piece", "terrain", "vehicle"
                });
                if (_solidMask == 0) _solidMask = ~0;
            }
            return _solidMask;
        }

        // ------------------------------------------------------------------ rapport
        private static void LogSettings()
        {
            ManagerNPCRP.Instance?.Log.LogInfo(string.Format(
                "[RpNpcAmbient] reglages : actif={0} errance={1}m portee={2}m facing={3}s escalier={4}/{5} descente={6}/{7}",
                Enabled, WanderRadius, PlayerRange, FaceSeconds,
                StairUpVel, StairForwardVel, StepDownUpVel, StepDownForwardVel));
        }

        private static void Report()
        {
            if (Time.time < _nextReport) return;
            _nextReport = Time.time + 15f;
            int near = 0, driving = 0, stuck = 0;
            foreach (KeyValuePair<BaseAI, Entry> kv in ByAi)
            {
                Entry e = kv.Value;
                if (e.character == null) continue;
                if (e.driving) driving++;
                if (e.stuckFor > 0.5f) stuck++;
                if (PlayerNear(e)) near++;
            }
            ManagerNPCRP.Instance?.Log.LogInfo(
                string.Format("[RpNpcAmbient] pnJ={0} pres={1} pilotes={2} bloques={3}",
                    ByAi.Count, near, driving, stuck));
        }
    }
}
