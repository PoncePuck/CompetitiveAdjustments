// File: CompetitiveSkating.Separation.cs
// Server half of CompetitiveSkating: two small helps for getting away from a defender.
//
//   First mover     the skater who commits to a move away from a nearby opponent first
//                   gets a short burst, unless that opponent had itself just moved.
//   Pressure escape extra acceleration away from an opponent who is closing fast.
//
// Both only ever add speed up to the cap the skating model passes in. Ported from the
// standalone CompetitiveSkating plugin (v1041), unchanged in behaviour.

using UnityEngine;

namespace CompetitiveSkatingMod
{
    internal static class Separation
    {
        // Opponents are found among the bodies the skating model is already tracking,
        // which is every live skater on the server.
        private static PlayerBodyV2 NearestOpponent(PlayerBodyV2 me, float range)
        {
            PlayerBodyV2 nearest = null;
            float best = range * range;
            Vector3 position = me.Rigidbody.position;

            foreach (var state in SkatingMovement.States.Values)
            {
                var other = state.Body;
                if (other == null || other == me || other.Player == null || other.Rigidbody == null) continue;
                if (other.Player.Role == PlayerRole.Goalie || other.Player.Team == me.Player.Team) continue;

                float distance = (other.Rigidbody.position - position).sqrMagnitude;
                if (distance < best)
                {
                    best = distance;
                    nearest = other;
                }
            }
            return nearest;
        }

        private static int MoveSign(Vector2 move) => move.y > 0.1f ? 1 : (move.y < -0.1f ? -1 : 0);
        private static int LateralSign(bool left, bool right) => left != right ? (right ? 1 : -1) : 0;

        public static void FirstMover(PlayerBodyV2 me, SkateState mover, ref Vector3 flatVel, Vector2 move,
            bool left, bool right, bool sprinting, Vector3 forward, Vector3 rightDir, float cap)
        {
            var cfg = Skating.Cfg;
            if (!cfg.FirstMoverBurst) return;

            float now = Time.fixedTime;
            int moveSign = MoveSign(move);
            int lateralSign = LateralSign(left, right);

            // A fresh commitment: a new direction on either axis, or sprint going down.
            bool initiated = (moveSign != 0 && moveSign != mover.PrevMove)
                             || (lateralSign != 0 && lateralSign != mover.PrevLat)
                             || (sprinting && !mover.PrevSprint);
            mover.PrevMove = moveSign;
            mover.PrevLat = lateralSign;
            mover.PrevSprint = sprinting;

            if (initiated)
            {
                if (now - mover.LastInit >= cfg.FirstMoveCooldown) mover.LastInit = now;

                if (now >= mover.CooldownUntil && (moveSign != 0 || lateralSign != 0))
                {
                    var opponent = NearestOpponent(me, cfg.FirstMoveRange);
                    if (opponent != null)
                    {
                        Vector3 intent = forward * moveSign + rightDir * lateralSign;
                        Vector3 toOpponent = opponent.Rigidbody.position - me.Rigidbody.position;
                        toOpponent.y = 0f;
                        bool movingAway = intent.sqrMagnitude > 0.0001f && toOpponent.sqrMagnitude > 0.0001f
                                          && Vector3.Dot(intent.normalized, toOpponent.normalized) <= cfg.FirstMoveAwayDot;

                        // No burst if the opponent committed first, inside the window.
                        float opponentLastInit = SkatingMovement.TryGetState(opponent, out var theirs) ? theirs.LastInit : -10f;
                        if (movingAway && now - opponentLastInit > cfg.ReactionWindow)
                        {
                            mover.BurstUntil = now + cfg.FirstMoveTime;
                            mover.CooldownUntil = now + cfg.FirstMoveCooldown;
                            me.Stamina.Value = Mathf.Max(0f, me.Stamina.Value - cfg.FirstMoveStamina);
                        }
                    }
                }
            }

            if (now >= mover.BurstUntil || (moveSign == 0 && lateralSign == 0)) return;

            Vector3 direction = forward * moveSign + rightDir * lateralSign;
            if (direction.sqrMagnitude < 0.0001f) return;
            direction.Normalize();

            float along = Vector3.Dot(flatVel, direction);
            if (along >= cap) return;
            flatVel += direction * Mathf.Min(cfg.FirstMoveAccel * Time.fixedDeltaTime, cap - Mathf.Max(0f, along));
        }

        public static void Escape(PlayerBodyV2 me, ref Vector3 flatVel, Vector2 move, bool left, bool right,
            Vector3 forward, Vector3 rightDir, float cap, bool applyStamina, float staminaScale)
        {
            var cfg = Skating.Cfg;
            if (!cfg.PressureEscape || me == null || me.Player == null) return;
            if (me.Player.Role == PlayerRole.Goalie || me.Stamina.Value <= 0.05f) return;

            int moveSign = MoveSign(move);
            int lateralSign = LateralSign(left, right);
            if (moveSign == 0 && lateralSign == 0) return;

            Vector3 intent = forward * moveSign + rightDir * lateralSign;
            intent.y = 0f;
            if (intent.sqrMagnitude < 0.0001f) return;
            intent.Normalize();

            var opponent = NearestOpponent(me, cfg.EscapeRange);
            if (opponent == null || opponent.HasFallen.Value) return;

            Vector3 toOpponent = opponent.Rigidbody.position - me.Rigidbody.position;
            toOpponent.y = 0f;
            if (toOpponent.sqrMagnitude < 0.0001f) return;
            toOpponent.Normalize();
            if (Vector3.Dot(intent, toOpponent) > cfg.EscapeAwayDot) return;   // not moving away

            Vector3 theirVelocity = opponent.Rigidbody.linearVelocity;
            Vector3 myVelocity = me.Rigidbody.linearVelocity;
            theirVelocity.y = 0f;
            myVelocity.y = 0f;
            float closing = Vector3.Dot(theirVelocity - myVelocity, -toOpponent);
            float pressure = Mathf.Clamp01((closing - cfg.EscapeMinClosing)
                                           / Mathf.Max(0.01f, cfg.EscapeFullClosing - cfg.EscapeMinClosing));
            if (pressure <= 0f) return;

            float along = Vector3.Dot(flatVel, intent);
            if (along >= cap) return;

            flatVel += intent * Mathf.Min(cfg.EscapeAccel * pressure * Time.fixedDeltaTime, cap - Mathf.Max(0f, along));
            if (applyStamina)
            {
                me.Stamina.Value = Mathf.Max(0f, me.Stamina.Value
                    - cfg.EscapeStaminaPerSecond * pressure * Time.fixedDeltaTime * staminaScale);
            }
        }
    }
}
