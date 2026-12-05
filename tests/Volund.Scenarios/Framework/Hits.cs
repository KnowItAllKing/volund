using System;
using System.Collections.Generic;
using UnityEngine;

namespace Volund.Scenarios.Framework
{
    public static class Hits
    {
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

        public static void Land(Character victim, HitData hit) => victim.Damage(hit);
    }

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
