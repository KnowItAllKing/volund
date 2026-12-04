using System;
using System.Collections.Generic;
using UnityEngine;

namespace Volund.Scenarios.Framework
{
    /// <summary>Hits applied the way the game applies them, for scenarios that need one exact hit.</summary>
    public static class Hits
    {
        /// <summary>
        /// A melee hit from <paramref name="attacker"/> on <paramref name="victim"/>, filled like a creature's or player's
        /// melee attack fills it (Attack.cs:1118-1139): attacker, hit type by attacker kind, point and direction. Damage
        /// is the caller's; no weapon, skill, push or status effect.
        /// </summary>
        public static HitData Melee(Character attacker, Character victim, HitData.DamageTypes damage)
        {
            var hit = new HitData();
            hit.m_damage = damage;
            Vector3 from = attacker != null ? attacker.transform.position : victim.transform.position + victim.transform.forward;
            hit.m_point = victim.GetCenterPoint();
            hit.m_dir = (hit.m_point - from).normalized;
            hit.SetAttacker(attacker);
            hit.m_hitType = attacker is Player ? HitData.HitType.PlayerHit : HitData.HitType.EnemyHit;
            return hit;
        }

        /// <summary>
        /// Lands <paramref name="hit"/> on <paramref name="victim"/> through the game's own entry point, as an attack does
        /// (Attack.cs:1186): Character.Damage, which sends the hit to the victim's owner (Character.cs:2244-2250).
        /// </summary>
        public static void Land(Character victim, HitData hit) => victim.Damage(hit);
    }

    /// <summary>
    /// The damage a character's owner applies, as the game reports it: Character.m_onDamaged fires once per applied hit,
    /// after the health write, with the damage and the attacker (Character.cs:2479, 2495-2497). Only the owner applies
    /// damage, so watch a character this process owns. Dispose it, or add it to a <see cref="Scope"/>.
    /// </summary>
    public sealed class DamageLog : IDisposable
    {
        public struct Entry
        {
            public float Damage;
            public Character Attacker;
            public float HealthAfter;
            public int Frame;
        }

        private readonly Character victim;
        private readonly List<Entry> entries = new List<Entry>();
        private bool open = true;

        public DamageLog(Character victim)
        {
            this.victim = victim ?? throw new ArgumentNullException(nameof(victim));
            victim.m_onDamaged += OnDamaged;
        }

        public IReadOnlyList<Entry> Entries => entries;

        public int Count => entries.Count;

        private void OnDamaged(float damage, Character attacker) => entries.Add(new Entry
        {
            Damage = damage,
            Attacker = attacker,
            HealthAfter = victim ? victim.GetHealth() : float.NaN,
            Frame = Time.frameCount,
        });

        public void Dispose()
        {
            if (!open) return;
            open = false;
            if (victim) victim.m_onDamaged -= OnDamaged;
        }
    }
}
