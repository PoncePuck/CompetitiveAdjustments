# CompetitiveAdjustments

Server-side and client-side gameplay, physics, visual, and network adjustments for **Puck** (this branch: the Steam beta branch; see [Game beta branch](#game-beta-branch)).

Built as a BepInEx-style plugin DLL loaded from `Puck/Plugins/CompetitiveAdjustments/`. Server config is a single nested JSON; client preferences are stored per-user. Clients joining a server without this mod stay fully inert. No Harmony patches install and no visuals change.

## Features

### Movement
- Skater dive, twist while sliding, slide influence.
- Goalie dive, standing dash, dash extend (speed curve), twist while sliding, stances.
- Goalie sliding reach reduction with configurable scale.
- Body collider radius (CompTweaks): `TorsoColliderRadiusFactor` and `HeadColliderRadiusFactor` scale a skater's main body capsule and head sphere and leave goalies alone. `GoalieTorsoColliderRadiusFactor` and `GoalieHeadColliderRadiusFactor` do the same for goalies only. All four default to 1 (vanilla) and are applied when a body spawns.
- Goalie leg pad scale: `GoaliePadScale` (uniform) times `GoaliePadScaleX/Y/Z` (the pad model's local axes), server driven. The pad's underside stays at its vanilla height above the ice, so pads grow up and out instead of into it. Each final axis is clamped to 0.1..4.
- Goalie leg pad offset: `GoaliePadOffsetX/Y/Z`, in metres, server driven, added to the pads in every pose. X is outward from the goalie's centre line (mirrored per pad, so positive spreads the pads apart), Y is up from the ice, Z is forward. Clamped to -1.5..1.5, `0` is vanilla. Separate from `ButterflyPadOffset`, which only widens the dropped poses; the two add up.
- Goalie blocker (`EnableGoalieBlocker`): a solid upright board on the stick hand, in front of the stick. It follows the stick positioner's shaft target and is fixed to the stick, so it goes round with the stick when the stick is swung to the other side. Server driven, off by default.
- Goalie glove (`EnableGoalieGlove`): a solid mitt on the other hand, held out to that side of the goalie. It rises and drops with the stick's aim and sweeps a little with it, but stays on its own side. Server driven, off by default, and independent of the blocker. Both deflect the puck the way a leg pad does; there is no catching. See [Goalie blocker and glove](#goalie-blocker-and-glove).
- No grunt on equipment saves (`MuteGoalieEquipmentGrunt`): a puck off a goalie's leg pads, blocker or glove does not play the goalie's grunt. A puck on the goalie's body itself still does, and so do body checks. Server side only, off by default (vanilla grunts on every save).

### Stamina
- Separate skater and goalie regeneration and drain curves.
- `SprintStaminaDrainRateOffset` corrects floating point drift on sprint drain.
- `LegacyStaminaRounding` (CompTweaks, off by default) keeps the stamina arithmetic of B1231 on the beta. Stamina replicates as one byte, and up to B1231 the server rounded its own value down to that byte's step whenever the step changed, so every drain cost a whole number of 1/255 steps, rounded up. The beta keeps the value exact, which on its own makes sprint last about 10% longer at the stock rate and small continuous drains (the skating costs) up to twice as long. Every stamina value in the config was tuned on the old arithmetic; `false` is the beta's own.
- `LegacyStaminaRecoveryRounding` (CompTweaks, off by default, only read while `LegacyStaminaRounding` is on) is the recovery half of the same rounding. In B1231 a gain that crossed a step lost what it had above it, which slows recovery by 2% at the stock rate (10.2 s for a full bar instead of 10) and by a quarter or more at some `StaminaRegenerationRate` / `FixedDeltaTime` pairs. `true` keeps that; `false` rounds drains only, so recovery runs at the exact configured rate.

### Visuals
- Arena rescale, offset, and rotation, with a custom arena prefab and collider clone.
- End-zone glass ramp: taller glass behind the nets, rising in a straight line from the end-zone faceoff dots to the end boards. Glass only, visuals and collision. See [End-zone glass ramp](#end-zone-glass-ramp).
- Goal net resize (per axis), thickness scale, back offset.
- Audio reverb zone follows the resized arena.
- Custom skater torso mesh and collider, with a client-side visibility toggle.
- Sprint shoulder trail (white motion lines while sprinting).
- Optional minimap rescale that tracks the synced arena scale.
- Debug clip-brush overlays for arena and player colliders.

### Stick
- Free blade.
- `FreeBladeKeepAboveIce` (CompAdjust, on by default, server only, inert unless free blade is on): a blade turned past the vanilla range no longer sinks into the ice. The game never tests the blade against the ice; it only rolls it about the shaft, and since the shaft meets the ice at a slant, a large roll swings the toe down through the surface. The stick is raised just far enough that the lowest point of the blade rests on the ice: first by geometry, from where the blade would be with the stick on its target, then by a small trim from where the blade actually is, since the stick hangs slightly under its target. A blade inside the vanilla +/-4 range is never touched, so stock stick handling is unchanged, and the correction comes in over the first two steps past that range. `FreeBladeIceClearance` (0 by default, up to 0.1) keeps an extra gap, for a drawn blade that still shows a sliver in the ice. With `Dashfall.EnableDebugLogs` on, the numbers are logged as `[FreeBladeIce]` twice a second ([FreeBladeIceClearance.cs](src/FreeBladeIceClearance.cs)).
- `CustomBladeKeepAboveIce` (CompAdjust, on by default, server only, inert unless another mod reshapes the blade): a blade that is longer than the game's own, such as CurvedStick's, reaches further from the shaft and so dips further into the ice when it is turned, inside the vanilla range too. With this on, such a blade is never deeper in the ice than the stock blade of the same stick would be in the same pose and at the same roll: the stick is raised by the difference, by the same geometry and trim as `FreeBladeKeepAboveIce`. The blade's shape is read from every mesh collider on the blade's object (CurvedStick cuts its blade into several), and the stock blade from the stick prefab, so the blade's length is not a setting here and any length works. A stick that still has the game's own blade is never touched. Independent of free blade; when both rules apply the larger lift wins. `CustomBladeIceClearance` (0 by default, -0.1 to 0.1) raises or lowers the custom blade against that reference. Debug lines are logged under `[FreeBladeIce]` as well.
- `CustomBladeEqualReach` (CompAdjust, on by default, server only, inert unless another mod lengthens the blade): the game puts a fixed point of the stick, the blade handle, at the end of its 2.5 m reach and never looks at the blade, so a blade made longer by another mod (CurvedStick's `/bladelength`) reaches further by what was added. With this on, such a stick is held back along the length of its blade by how far its toe stands out past the stock blade's toe, so every blade length reaches exactly as far as the stock blade at any aim and any roll, and the added length lies toward the player. Both blades are measured from their colliders (the stock one from the stick prefab), so no length is configured. A stick with the game's own blade, or one whose toe is not further out (a curve alone), is never touched. Applied before the two ice rules, which then work from the held back position. With debug logs on, the measured lengths are logged once per blade shape and the offset every two seconds under `[FreeBladeIce]`.
- `CurvedStickBladeLengthEnabled` (CompAdjust, off by default): unlocks the blade length section of the CURVE tab of the F4 panel. While it is off that section is greyed out, and SAVE & APPLY and RESET CURVE on the tab leave the blade length as it is. It reaches clients with the feature flags, so a change from the admin editor or `/reload` greys or unlocks the section on an open panel. Only the tab is gated: CurvedStick's own `/bladelength` chat command belongs to that mod and is not affected.
- Stick spin fatigue: a speed limit on the blade, earned by spinning it.
- Higher stick (activate angle plus max angle).
- Slash: a stick hit near its knob cannot be moved by another stick; the effect ramps up linearly to vanilla at the middle of the stick (`SlashDisabled`, `SlashImmovableUntil`, `SlashVanillaFrom`, as fractions of stick length from the knob). With `SlashVanillaFromBlade` (on by default) the vanilla part is the blade and nothing else: where each stick's own blade starts is measured from its colliders and used in place of `SlashVanillaFrom`, so the ramp runs down the whole shaft and only the blade blocks another stick as in vanilla. A stick whose blade cannot be found keeps `SlashVanillaFrom`. With `SlashPassThrough` (on by default), two sticks pushed into each other hard enough above the vanilla part go through each other instead of locking: `SlashPassThroughPush` (default `0.5` m) is how far the two players' aims would drive the sticks through each other where they touch. A pass, once started, lasts until the sticks no longer overlap, and a stick touched on its vanilla part never passes. Because scaling the contact does not always hold against a hard hit, a stick touched only by another stick on its immovable part is also put back after the physics step to where its own motion would have had it (`SlashPutBack`, on by default; a step in which the stick also touched the ice, the boards, the puck or a body is left alone).
- Stick-body collision (`StickBodyCollision`). Whether sticks also collide with a goalie's leg pads is its own switch, `StickPadCollision` (on by default, only read while `StickBodyCollision` is on): the layer rule behind `StickBodyCollision` reaches the pads or not depending on `ThinSkaterBodies`, so the pads are set directly and `false` lets a stick pass through them. A stick can be stopped from pushing or turning what it hits on another player, with one switch each (all off by default): `StickImmovableSkaters` for a skater's body, `StickImmovableGoalies` for a goalie's body without the pads, `StickImmovableGoaliePads` for a goalie's leg pads. The goalie blocker and glove count as leg pads for both `StickPadCollision` and `StickImmovableGoaliePads` when they are on.
- Stick unstuck (`StickUnstuck`, its own switch, independent of `StickBodyCollision`; a config from before the switch existed inherits its `StickBodyCollision` value): a stick dragged further than `StickStuckDistance` (2.66 m by default) from its own player's body passes through everything until it is back within `StickUnstuckDistance` (2.52 m by default). The distance is from the stick's origin, near the blade end, to the body's origin. Either set to `0` is worked out by the server: it measures how far that kind of stick is held from the body at any aim (2.64 m for a skater's stick) and puts the stuck distance 0.05 m past that and the unstuck one 0.20 m under it (2.69 and 2.44). One `[StickUnstuck]` line per kind of stick in the server log gives the measured range and the distances worked out from it. See `src/StickUnstuckRange.cs`.
- Stuck needs contact (`StickUnstuckNeedsContact`, on by default, `StickUnstuckContactTime` 0.1 s, server only): a stick nothing touches goes past its normal range on its own (it trails a moving player by 0.04 m for each m/s, and a fast swing carries it on), so a distance wide enough for that lets a caught stick go a long way first. With this on, a stick or its shaft only counts as stuck while something other than the puck, the ice or its own player is touching it. Past `StickStuckDistance` touching is enough; the shaft and blade-target measures also want the contact to have lasted `StickUnstuckContactTime` without a break. A stick 0.95 m past the stuck distance counts as stuck whatever touches it. Off, distance alone decides, and a distance left at `0` is worked out with about a metre of margin. See `src/StickUnstuckContact.cs`.
- Stick unstuck by the blade's target (`StickBladeUnstuck`, off by default, only while `StickUnstuck` and `StickUnstuckNeedsContact` are on, server only): an optional second measure for the whole-stick rule. Distance to the body only says a stick is caught once it is further out than a stick ever is. With this on the whole stick is also let go once the blade handle is `StickBladeStuckDistance` (1 m by default) further from its player's body than the point the game is pulling it to, while something that is not another stick has been holding the stick. A stick pressed against something is not further out than it is being pulled to and does not count; one being carried off, or hooked round something and pulled in, does.
- Coming back on (`StickBladeUnstuckDistance`, 0.5 m by default, whenever `StickUnstuck` is on, server only): a stick that was let go gets its collisions back once it is inside `StickUnstuckDistance` and its blade handle is within this distance of where the game is holding it. Without the second part a stick came back on a tick after it was let go, still at whatever had caught it, and was caught again at once. A stick that is back at its target and no further from its player than it is being held comes back on even outside `StickUnstuckDistance`. Either way the collisions also wait until no part of the stick is still inside something it would collide with, for 1.5 s at most; the shaft rule waits the same way.
- Stick unstuck for the shaft (`StickShaftUnstuck`, on by default, only while `StickUnstuck` is on, server only): the rule above only sees the blade end. With this on, once the shaft handle (where the hands hold the stick) is further than `StickShaftStuckDistance` (1 m by default) from where the game is holding it, while something is holding the shaft, the shaft alone passes through everything until the handle is back within `StickShaftUnstuckDistance` (0.5 m by default) of that point. The blade keeps colliding throughout. These two are measured from the shaft's target, not from the body: the knob is normally up to 2.8 m from the body when the stick is pulled in. Keep the unstuck one above 0.35 m, which is how far a stick trails at a sprint. With debug logs on, the server log says when a shaft is released and restored. See `src/StickShaftUnstuck.cs`.
- Anti-slingshot: a stick that was caught on another player's stick or body returns to its target at a bounded speed instead of snapping back and hitting the puck. The return starts fast and eases off as the stick arrives: `StickAntiSlingshotMaxSpeed` (m/s) while it is `StickAntiSlingshotSlowdownDistance` (m) or more from its target, down to `StickAntiSlingshotMinSpeed` (m/s) at the target. Enabled with `EnableStickAntiSlingshot`; `StickAntiSlingshotContactTime` is the seconds of contact before it arms. Sticks that were never held are untouched. Off by default.
- Momentum and flex: a puck leaves the stick faster after a long swing, or when the blade was slammed on the ice just before the shot, and the shaft visibly bows while it is loaded (`EnableStickFlex`, see below). Off by default.
- Stick flip fix (`StickFlipFix`, CompAdjust, on by default, server only): in the unmodded game a stick swung down hard can turn end for end for a moment, knob out in front and blade at the skates. The stick aim overshoots past straight down, the point the blade is sent to crosses to the other side of the aim pivot, and the pose the stick is pulled into turns round with it. With this on, that point is never let closer than `StickFlipFixMinDistance` (default `0.2` m, held between 0.05 and 0.4) in front of the pivot. At the steepest aim the game allows it is 0.43 m in front, so nothing changes until the aim has overshot by about five degrees. With debug logs on, the server log says when it acted and how far the aim had gone. See `src/StickFlipFix.cs`.
- Mid-stick collider, disable shaft/stick collision, alter stick positioner output, stick speed decay.
- Client-side blade spin clamp (Free Blade Spin Lock) with configurable min/max.
- `StickFollowsBodyTeleport` (CompTweaks, on by default, server only): a stick is moved with a body that teleports. B1231's `PlayerBody.Server_Teleport` moved the stick too, zeroed its velocity and reset its PID controllers. The beta has no teleport, so a body that is moved directly (another mod placing players on a faceoff dot after the respawn, for instance) leaves its stick behind, and the stick's controller drags it back across the rink at extreme speed. When a body moves more than 1.5 m or turns more than 60 degrees in one physics tick, its stick is moved by the same motion; a stick more than 5 m from its body is put back where the game spawns one. Both zero the stick's velocity and reset its controllers. With `Dashfall.EnableDebugLogs` on, each one is logged as `[StickTeleportFollow]`.

### Puck
- Puck scale, server driven, applied to all live pucks.
- Drag tuning: speed-dependent drag, height-dependent drag. `PuckHeightLimit` is a height above the ice of the rink the puck is on, so it holds on a MaxPractice practice sheet (see [MaxPractice practice sheets](#maxpractice-practice-sheets)).
- Ball mode, banana mode.
- Random puck drop, puck through bodies, puck through groin.

### Puck and stick physics calibration (Puck B897)

These notes record how the spawn-time overrides line up against vanilla B897, verified against the decompiled `Puck`, `Stick`, and `StickPositioner` sources. They matter because several overrides currently match vanilla exactly and so do nothing, while one deviates sharply.

Overrides that match vanilla and are effectively no-ops. `PuckMaxSpeed` (30), `PuckStickTensor` (0.006, 0.002, 0.006), and `ShaftHandleProportionalGain` (500) are identical to the game's serialized defaults, so re-applying them at spawn changes nothing.

`StickOnPuckInverseMass` defaults to 1.0, which is the neutral contact value. At 1.0 the puck-on-blade contact resolves with the real masses and the mod adds no grip. Lowering it below 1.0 makes the stick behave heavier in the contact, which is the lever for the "puck keeps disengaging" complaint.

The puck inertia tensor is re-applied by the game every `FixedUpdate`, using the larger `stickTensor` while the puck touches a stick and the smaller `defaultTensor` (0.002 on every axis) otherwise. Tuning grip through `PuckStickTensor` is therefore live, but only takes effect while the override differs from the vanilla value.

`AlterStickPositionerOutput` forces `StickPositioner.outputMin` and `outputMax` to plus or minus `StickPositionerOutputMax`. This is the PID clamp on `raycastOriginAngle`, the per second rate at which the stick aim sweeps, in other words the maximum stick swing speed. The decompiled field initializer is plus or minus 15, but the live prefab may serialize a higher value, so treat 15 as a floor reference rather than the exact vanilla number. Setting it well above the vanilla clamp removes the swing rate damping and makes the stick snappier, which can read as a looser blade and can drag the blade target through tie-ups. Tune against the actual in-game vanilla swing feel.

Tie-ups are a vanilla B897 mechanic. `Stick.Server_OnCollisionStay` reduces the blade PID gain when your blade (tag "Stick Blade") contacts another stick's shaft (tag "Stick Shaft"). `DisableShaftCollision` and the stick-on-stick contact-mass branch in `Utils.cs` both interact with this, so they are the first places to look when tie-ups feel wrong.

There is no friction coefficient anywhere in the B897 C#. Blade and puck friction lives on the prefab colliders in the asset bundle, so it is not a value the game or this mod sets in code.

### Stick spin fatigue

Nothing in the game limits how fast the blade turns. `PlayerInput` clamps the angle's RANGE and the mod's own spin lock replaces that clamp with a wrap, but the rate is whatever the scroll wheel emits. A wheel built on a bearing rather than a notched detent emits far more of those events than a hand can click, so it can hold the blade in a permanent full-speed spin. `StickSpinFatigueEnabled` (on by default, in `CompAdjust`) caps the blade's angular speed once a player has turned it a whole revolution one way inside `StickSpinFatigueWindowSeconds`.

The cap lasts `StickSpinFatigueSlowSeconds` from the last fast revolution, and stacks: the first is `StickSpinFatigueLimitDegreesPerSecond`, each further one multiplies by `StickSpinFatigueStackFactor` up to `StickSpinFatigueMaxStacks`, which at the defaults is 360, 216, 130 then 78 degrees per second. Stacks are earned on what the player ASKS for rather than on what the cap lets through, so keeping the wheel spinning keeps deepening it; they clear together once the slowdown has been over for `StickSpinFatigueRecoverySeconds`.

Everything is measured in degrees of blade rotation, not wheel notches, so the binding's own scale is irrelevant: one unit of `BladeAngleInput` is `Stick.bladeAngleStep` degrees (12.5 on the stock prefab), which puts a revolution at 28.8 units. The default trigger therefore asks for 57.6 scroll steps per second sustained across half a second, which a notched wheel cannot reach, and the whole feature is inert unless `FreeBladeEnabled` is on, since vanilla's +/-4 range cannot hold a revolution.

It runs on both ends ([StickSpinFatigue.cs](src/StickSpinFatigue.cs)). The client limits its own input, which is what everyone sees, because the blade pose comes from the owner's value relayed back through the server. The server then re-applies the limit to the value each client asks it to relay, so a client with the limiter removed gains nothing; that half runs a deliberately looser cap and should never be the one that bites. Set `StickSpinFatigueServerEnforced` to false to leave the rule entirely to the clients.

The enable flag rides a spare bit of `ConfigSyncPackage.BoolFlags` rather than only the `PPKB/ConfigFull` JSON, which is what makes it behave on a server older than the feature. `FromJsonOverwrite` leaves a field the server never sent at whatever the client already had, so carrying it in the JSON alone would have left a client on an old server limiting itself while nobody else was. A server too old to set the bit sends 0, and 0 is the right answer.

### Stick momentum and flex

The blade is at full speed a few centimetres into a swing, because the aim's sweep rate is capped, so in the stock game a wind-up from behind the body hits about as hard as a flick. The blade also never collides with the ice, so bringing the stick down before a shot does nothing. `EnableStickFlex` (in `CompTweaks`, off by default, server only) adds both, and shows it: the shaft bows while the stick is loaded.

When a puck leaves a stick it gets extra speed along the direction it is already leaving in, as the shooter sees it, so the aim is untouched:

`extra = swing speed x (StickFlexMomentumBonus x momentum + StickFlexSlamBonus x slam + StickFlexPressBonus x press)`

Momentum, slam and press are each between 0 and 1, and none ever reaches 1: each is 0 at its `Min` value, 0.9 at its `Full` value, and from there climbs ever more slowly (0.99 at twice the distance from `Min` to `Full`, 0.999 at three times). The climb is steepest at the start, so halfway from `Min` to `Full` is already 0.68. `Full` is where a very good swing or slam lands, and 100% is not on the scale. Swing speed is the blade's recent speed along the shot, never more than the puck's own, so a stick that is not swinging adds nothing however it is loaded and a puck that glances off a loaded stick is not thrown forward. The result never exceeds `PuckMaxSpeed`, and the shot spends what the stick had.

- Momentum is how far the blade has lately travelled one way, measured from the player's own body so skating and turning earn nothing. It is 0 at `StickFlexMomentumMinSwing` metres (1 by default) and 0.9 at `StickFlexMomentumFullSwing` (3): an ordinary shot measures a little over 2 m and reads about 0.75. Only the part made at speed is the swing: the run, back from the shot, in which the blade kept to half its own top speed or more. A stick brought to the puck at an easy pace, held just behind it and jabbed through has only the jab to its name, however far the approach went (in game that read 2.4 m in 0.33 s before this). The run is no longer than its path, and it is timed: it starts where the blade last turned back (so a wind-up is not part of the swing that follows it), where it last stayed slower than a drift for more than a twentieth of a second, or where it has turned further in all than one swing can (a stick kept circling is not one long swing). A swing shorter than `StickFlexMomentumMinTime` seconds (0.05) counts for nothing, one of `StickFlexMomentumFullTime` (0.2) or more for all of its distance, and in proportion between: 0.09 s for a quarter, 0.125 s for a half. The aim moves the blade two metres in a tenth of a second, so distance alone cannot tell a jab from next to the puck from a wind-up; the time it took can. Set the full time to 0 to ask nothing of a swing's length. Travel fades with a time constant of `StickFlexMomentumMemory` seconds, and back-and-forth stickhandling cancels itself out. Only travel the player's aim also swept counts, so a stick released from a tie-up earns nothing, and touching another player's stick or body empties it.
- Slam is the blade coming down onto the ice from `StickFlexSlamMinHeight` metres or more. It is 0 at a downward speed of `StickFlexSlamMinSpeed` (1 m/s by default) and 0.9 at `StickFlexSlamFullSpeed` (6.5): a 3 m/s slam is 0.57, a 4 m/s one 0.72 and a 5 m/s one 0.81. That is then scaled by how far the blade came down in one go, measured from where it last started coming down, not from the highest it was carried: nothing at `StickFlexSlamMinHeight`, all of it from `StickFlexSlamFullHeight` (0.8 m), so a downswing from 0.5 m counts for a little over half and a quick tap from just over the ice for next to nothing, however fast the tap. How far it came down is measured the way a swing is, over the part of the drop made at half its top speed or more, so a stick lowered from where it was carried to just over the puck and then jabbed down has the height of the jab alone. And by how long the blade was off the ice before it came down: nothing up to `StickFlexSlamMinAirTime` seconds (0.15), all of it from `StickFlexSlamFullAirTime` (0.4). A small turn of the aim lifts the blade a long way, so a flick up and straight back down has the height and the speed of a slam; what it does not have is a wind-up, and it now counts for nothing. It stays whole for the first half of `StickFlexSlamWindow` seconds and is gone by the end, so the shot has to follow the slam.
- Press is the weight put into a wrist shot: the stick aimed further down than it takes to reach the ice while the puck is on the blade. The blade cannot go lower, so the aim is pushed into the ice, and what is measured is how far under the ice the end of the aim would be at full reach, in metres. It grows as the blade is brought in closer to the body, since that is what aiming further down does. It is 0 at `StickFlexPressMin` (0.2 m by default) and 0.9 at `StickFlexPressFull` (0.8). It takes `StickFlexPressTime` seconds (0.1) to build, about two thirds of it in that long and nine tenths in a little over twice that, and lets go three times more slowly, so easing off as the blade sweeps out does not lose it at once. It counts for a puck that was carried only; a struck puck has its slam. `StickFlexPressBonus` (0.2) is its share of the swing speed; 0 turns it off.

Only shots count. Stickhandling lets go of the puck many times a second, so a release is only looked at when the puck leaves at `StickFlexMinShotSpeed` (10 m/s by default, as the shooter sees it, so without their skating speed) or more. Anything slower gets no extra speed, spends nothing and is not reported. A puck that was only on the stick for a moment (a strike, not one caught and swept) also has to have been made fast by that stick: it must leave a third faster than it arrived, both as the player sees them. A tipped or deflected puck arrives fast and leaves no faster, and the taps of a quick dangle send back a puck that came about as fast as it goes, so neither is a shot: nothing is added, spent or drawn. A shot, a one-timer included, leaves far faster than the puck was going before. On top of that, within `StickFlexHandlingTime` seconds (0.4) of the same stick letting the puck go, sending it back the other way is stickhandling however hard the tap, unless a slam is loaded, since a slapshot after a dangle has its wind-up behind it; 0 switches this rule off. A puck clipped again by the blade on its way out of a shot is the same shot, not a second one. With `DebugStickFlex` each release left out this way is written to the server log (not the chat) as `[StickFlex] ... not a shot (...)` with the speeds it was judged on.

`StickFlexShotSpeedMultiplier` scales every such shot, loaded or not, as the shooter sees it: 0.85 makes shots 15% slower and leaves handling and soft passes alone, and 1 (the default) changes nothing. A slowed shot is never slowed below `StickFlexMinShotSpeed`, so it cannot end up slower than a release that just missed counting. It needs `EnableStickFlex`; set both bonuses to 0 to have the multiplier alone.

A struck puck (slapshot, one-timer) gets its extra speed on the tick the contact ends. A puck that was carried on the blade for a tenth of a second or more (wrist shot) has to stay clear of the stick for two physics ticks first, so chatter on the blade during the sweep does not throw it off early.

`StickFlexVisual` (on by default) draws it. The shaft bows while a stick is loaded, after a slam for as long as the slam lasts, or while it sweeps a puck along at something like shot speed (by its momentum and by how hard it is pressed into the ice), and springs back through straight when the shot is gone. The middle of the shaft bulges the way the puck is going, so a backhand bows the opposite way to a forehand. Before the puck has left, that is the way the blade has been moving over the last moments, level (the downward part of a slam is left out, so the shaft never bows at the ice); when the puck leaves, it is the shot's own direction. With nothing to go by, or a direction that runs along the shaft, it bulges outward, away from the stick's own player. A bow keeps the side it started on until the stick is straight again, but for moving once to the shot's direction. `StickFlexVisualTurn` turns the side about the shaft, in degrees (0 by default; 180 is the opposite side); the whole shaft is in the bow, from the knob right down to the blade, turning a little about each end, while the knob and the blade stay where they are and the blade keeps its shape, so it still sits on its collider. The shaft is bent about its own middle line, measured from the stick's mesh (the game's two handles are not on it), and each cross-section is moved whole, so the shaft bends without twisting. `StickFlexVisualBend` is how far the middle stands off straight at a full load, in metres (0.1 by default); a full load is never reached, so what is seen is a share of it. The server works the bow out and sends it, a handful of small messages per shot, and players need the mod to see it. A client older than mod build 11 has no handler for the message and keeps drawing straight sticks, draws the bow the way it first was, twisted (build 9), or draws it short of the knob and blade and has no FLEX tab to send its own flex from (build 10), so a server with both `EnableStickFlex` and `StickFlexVisual` on asks such a client to update; with either off it asks nothing new. It works with Curved Stick: the bowed stick is a copy of whatever the stick is being drawn as, curved blade included ([StickFlexVisual.cs](src/StickFlexVisual.cs)). Replays are not flexed.

`StickFlexPersonal` (on by default) gives each player their own flex, picked on the FLEX tab of the F4 panel: 55 (softest) to 115 (stiffest), with 85 the standard stick that every number above describes. The tab has a side view of the shaft under load next to the standard stick, a slider and SAVE & APPLY, and says what the server does with the rating. On a server the tab is only in the strip once that server has said players' own flex is in use there, so not with `EnableStickFlex` or `StickFlexPersonal` off and not on a server without this mod; a server that has answered is asked again every few seconds while the panel is open, so the tab follows a setting changed meanwhile. In the menus, with no server, the tab is there and the rating can be set ahead of joining. A stiffness is worked out from it, `1 + StickFlexPersonalRange x (flex - 85) / 30`, which is 0.75 to 1.25 at the default range of 0.25. Every measurement (swing, slam speed, press) is divided by the stiffness before it is read, and what the load gives is multiplied by it, so a soft stick loads sooner and tops out lower and a stiff one asks for more and gives more: a 1.5 m swing reads 0.51 on the softest stick, 0.44 on the standard one and 0.26 on the stiffest, an ordinary 2.2 m one 0.67, 0.75 and 0.73, and a 3 m one 0.73, 0.90 and 1.00. A softer shaft is also seen to bow further for the same load (up to 43% further at 55, 23% less at 115). Set `StickFlexPersonalRange` to 0 to leave shots alone and keep the look, or `StickFlexPersonal` off to give everyone the standard stick. The rating is kept in each player's own config and sent to the server on joining and on SAVE & APPLY; a player without this build plays the standard stick ([StickFlexOwn.cs](src/StickFlexOwn.cs)).

`StickFlexAffectGoalies` includes goalie sticks. `DebugStickFlex` tells each shooter in chat what each shot measured, in one short line in smaller type (`Flex: swing 75% (2.2m 0.24s), slam 0%, press 63% (0.50m), puck 18.2>22.4`: the swing's share, metres and seconds, the slam's share, speed, the metres it came down and the seconds it was off the ice first (`slam 81% (4.9m/s 1.0m 0.45s)`), for a carried puck the press's share and metres, and the puck's speed before and after), and logs a longer line on the server that also has the blade's speed and whether the puck was struck or carried. The default numbers are estimates and are meant to be tuned with it ([StickMomentumFlex.cs](src/StickMomentumFlex.cs)).

### Physics and tuning (CompTweaks)
- Turn acceleration, brake, and max speed for skaters and goalies.
- Forwards, backwards, and sprint acceleration curves with scaling factors.
- Post-slide turn curve.
- Solver iterations, fixed delta time.
- Soft boards (`EnableSoftBoards`).
- Board bounce tweak (`EnableJohnBoardBounceTweak`, off by default). A stick pressed against the boards pushes its player away from them and turns them; with this on, `JohnBoardBounceLinearReduction` (default `0.15`) of the push is cancelled and the turn is left as it is. The flag used not to be read at all and the reduction was always applied, so a server that wants to keep that behaviour has to set the flag to `true`. It only acts on the boards: the reduction used to be applied on every surface the stick ray landed on, which on the ice was a push straight down on the body that grew as the blade came in close (lower stance, slow stand-up and scraping the ice in a crouch while handling the puck near the feet).

### Skating (CompetitiveSkating)

A port of the standalone CompetitiveSkating plugin, off by default (`EnableCompetitiveSkating`).

- **Lateral skating.** Hold Q or E to push left or right. Sideways speed is its own channel on the server, with its own acceleration, cap, glide friction and stamina cost, so it adds to forward skating instead of steering it.
- **Carve.** Hold C on the ice to drop into a carve: sideways speed is shed and partly turned into forward speed, and turning is boosted, at a stamina cost.
- The forward and backward acceleration shaping, speed caps, softened body hits, rear bumps, first-mover burst and pressure escape that the original shipped alongside them. Each has its own values in the section.

The server runs the model ([CompetitiveSkating.Movement.cs](src/CompetitiveSkating.Movement.cs)); the client only maps the three keys onto the game's own lateral and slide inputs ([CompetitiveSkating.Input.cs](src/CompetitiveSkating.Input.cs)), and only while the server reports the section on. The carve key is sent whenever it is held: whether the body is on the ice is the server's call alone, because a client cannot tell on a MaxPractice practice sheet (see below). The keys are stored with the other client keybinds, in `config/ModHub/DashFall/PonceKeybinds.Skater.json` as `lateralleftkey`, `lateralrightkey` and `carvekey` (defaults `Q`, `E`, `C`; same chord format as the other entries). A file watcher re-reads the file about half a second after it changes on disk, so an outside settings UI only has to rewrite it. Not carried over from the original: the ESC-menu rebind page, the crossover rhythm boost, and the tackle threshold overrides (CompTweaks owns `Tackle*`).

If the standalone plugin is still installed alongside, the section stands down and logs a warning, so skating is never applied twice.

### MaxPractice practice sheets

MaxPractice can build extra copies of the arena's rink during warmup (`/rink new`). Its default layout stacks them 40 m below and above the arena, and the two ends get different copies: the server builds a sheet's colliders and nothing else, every client draws it and gets no colliders at all. Two things in this mod did not hold up on a sheet:

- **Anything the client asked of the ice.** `PlayerBody.IsGrounded` is a raycast onto the ice from wherever the body is, so on a client it is false for as long as the player skates on a sheet. The carve key was only sent while it was true, so carving never worked there; it is now sent whenever the key is held and the server, which has the sheet's ice, decides ([CompetitiveSkating.Input.cs](src/CompetitiveSkating.Input.cs), [CompetitiveSkating.Movement.cs](src/CompetitiveSkating.Movement.cs)). Held in the air the chord does nothing until the body lands with it still down. The sprint shoulder trail had the same test; it now goes by the replicated sprint state alone, which the server already ends the moment a body leaves the ice ([SprintShoulderTrail.cs](src/SprintShoulderTrail.cs)).
- **Heights read straight off world Y.** `PuckHeightLimit` was compared with the puck's world Y, so on the upper sheet a puck lying on the ice was 38 m over it and on the lower one never reached it. It is now measured from the floor of the sheet under the puck, as MaxPractice reports it through `RinkSheets.SheetFloorAt` ([PracticeSheets.cs](src/PracticeSheets.cs)). That is exactly 0 on the arena's rink, so nothing changes there. It is looked up by reflection: without MaxPractice the floor is 0 everywhere, as before. The log says `PracticeSheets: MaxPractice found` once it is in use.

Read through for the same two problems and left as they are, since the code already holds on a sheet (none of this has been tried in game yet): dives, dashes, stances and the skating model test the ice on the server, which has the sheet's colliders; a sheet copies the arena's colliders with their tags and their soft-board material; `StickFollowsBodyTeleport` leaves alone a stick that MaxPractice moves together with its body; and the wire range keeps vanilla's +/-50 m on Y, which is what the stacked layout is sized for.

### Network
- **Chunked position sync** ([src/Net/](src/Net/)). Replaces the vanilla 16-bit position quantisation with a per-object chunk offset table. Vanilla precision (1.5 mm grid) is preserved while range extends to +/-4 km. Hysteresis-driven chunk handoffs with deferred apply by tickId. A client-side reject filter guards against the rare cross-channel race.
- Reliable bulk snapshot on late join, plus a client-initiated request once the client's CMM handler is registered.
- Inert on vanilla servers, gated on `_hasSyncedTweaks`.
- `SyncClockCatchUp` (CompTweaks, on by default, server only): the time stamped on object updates keeps up with real time after the server stalls ([SyncClockGuard.cs](src/SyncClockGuard.cs)). That time is simulated time, and a stall the server cannot make up is skipped, so after one long frame (the one that respawns every player for a faceoff, for instance) the stamps are behind for good. A dedicated server runs one physics step per frame and the game's frame pacer catches up a limited backlog and drops the rest; a listen host loses whatever part of a frame is over Unity's per-frame cap. Clients run their playback on real time and correct by at most 4%, so until they have eased back they draw every moving object coasting past its newest update, sticks most visibly: "sticks go ultra fast for a second or two after a faceoff". The skipped time is put back on the stamp on the next tick, read from the frame pacer on a dedicated server and from the frame cap on a host; a server that falls behind some other way for more than 0.3 s is corrected the same way, except where the frame pacer is read, since it makes a backlog up by itself. The simulation itself is untouched. Silent by default; with `Dashfall.EnableDebugLogs` on, every correction and every server frame over 50 ms is logged as `[SyncClock]` (at most one line per 5 s), and one line reports the simulation mode, step rate, frame cap and whether the frame pacer could be read.

## Repository layout

```
src/                            all source
  ArenaTweaks.cs                custom arena prefab spawn / collider sync / audio reverb / network-bounds lifecycle
  GoalNetTweaks.cs              goal net rescaling, synced-tweaks state machine, refresh runner
  StaminaPatch.cs               skater / goalie stamina drain and regen
  StickAnglePatch.cs            free blade, spin lock, high sticking
  FreeBladeIceClearance.cs      a free blade past the vanilla range, or a longer custom blade, is kept out of the ice
  Slash.cs                      how far a stick can be moved by another, by where it is hit
  StickSpinFatigue.cs           blade speed limit earned by spinning, client and server halves
  StickOnBodyCollisions.cs      stick-body collision rules
  StickOnBodyImmovable.cs       a stick cannot push or turn another player's body or pads
  StickPositionerPatch.cs       stick positioner output alteration
  MovementPatch.cs              turn / accel / max-speed
  DashMod.cs / DiveMod.cs       dash and dive
  TwistMod.cs / SlideInfluenceMod.cs   twist while sliding, slide influence
  CompetitiveSkating.{Config,Input,Movement,BodyContacts,Separation}.cs   lateral skating and carve
  GoalieDashExtend.cs / Stances.cs     goalie dash extend, stances
  GoalieGloveBlocker.cs         goalie blocker and glove, hung on the stick positioner
  GoalieEquipmentGrunt.cs       no grunt for a puck on goalie pads, blocker or glove
  BallModePatch.cs              puck physics flavour switch
  BoardColliderPatch.cs         soft boards / bounce
  Tweaks.PlayerBodyPatch.cs     custom torso mesh, clip brushes
  Tweaks.PuckPatch.cs           puck-side patches
  Tweaks.StickPatch.cs          stick-side patches
  SprintShoulderTrail.cs        sprint shoulder trail visual
  PracticeSheets.cs             floor of the MaxPractice practice sheet under a point, by reflection
  ModMenuHub.cs                 shared Ponce mod-menu hub, no longer used by this mod (see below)
  ServerConfig.cs               nested JSON config (Dashfall / CompAdjust / CompTweaks / CompetitiveSkating)
  DashFall.Theme.cs             the look of the client UI: colours, sizes, widget factories
  DashFall.Glass.cs             the game's glass, window fade and darkened rink, for the client UI
  DashFall.{Config,UI,HUD,Input,ClientRunner,RoleSuppression,ServerBridge,Parsing}.cs   DashFall-side runtime
  Companion.PluginCore.cs       companion (client-only) plugin
  Tweaks.PluginCore.cs          comp-tweaks plugin core
  CompetitiveAdjustmentsGameMod.cs / DashFallGameMod.cs / CompetitiveSkatingGameMod.cs   BasePlugin entry points
  CompatAliases.cs              global using PlayerBodyV2 = PlayerBody
  Utils.cs / SmallPatches.cs    shared helpers and version constants
  Net/
    NetworkBoundsPatch.cs       Harmony prefix on Encode/DecodeSynchronizedObject, enable/disable orchestration
    ChunkRegistry.cs            per-id ChunkSlot table and axis encode/decode helpers
    ChunkSyncServer.cs          per-tick hysteresis sweep, OWPMOD/Chunks reliable broadcasts, late-join bulk
    ChunkSyncClient.cs          CMM handler dispatch, reject filter, bulk request on enable
CompAssets/                     Unity project sources for the bundled prefabs (built externally)
libs/                           third-party DLLs referenced by csproj
```

The chunked sync system is documented in the design notes at `findings/README.md` (local reference, not part of this repo).

## Building

```pwsh
dotnet build CompetitiveAdjustments.csproj --nologo -v q
```

Targets `netstandard2.1`. The output DLL is auto-copied to the configured deploy directory by the `CopyToPuckPlugins` MSBuild target.

References (resolved from `libs/`):

- `0Harmony.dll`
- `Puck.dll`, `Puck.Core.dll`, `Puck.UI.dll`, `Assembly-CSharp-firstpass.dll`
- Unity engine modules: `Core`, `Physics`, `Cloth`, `Audio`, `JSONSerialize`, `UIElements`, `UI`, `TextRendering`, `AssetBundle`
- `Unity.Netcode.Runtime`, `Unity.Collections`, `Unity.InputSystem`, `Unity.TextMeshPro`
- `DOTween`, `AYellowpaper.SerializedCollections`, `System.Memory`, `System.Text.Json`

### Asset bundles

`assets/compassets` and `assets/groin` are Unity-built AssetBundles consumed at plugin load. The `CompAssets/` directory contains the Unity project that produces them. Rebuild via *Assets > Build CompAssets Bundle* in Unity. The build target then copies the result to the deploy folder.

## Game beta branch

This branch (`oomtm-dev-claude-beta`) targets the Steam **beta** branch of Puck. `libs/` holds the beta's `Managed` assemblies and the project additionally references `Puck.Core.dll` and `Puck.UI.dll`, which the beta split out of `Puck.dll`. It does not build against B897/B1231 any more; the pre-beta mod stays on `oomtm-dev-claude`.

The beta is a restructuring of the game code more than a behaviour change, so the port is a mapping:

| Up to B1231 | Beta | Where the mod handles it |
| --- | --- | --- |
| `Manager.Instance` singletons | private static `instance` on `MonoBehaviourSingleton<T>` / `NetworkBehaviourSingleton<T>` | `MonoSingleton<T>.Instance`, `NetSingleton<T>.Instance` in [GameAccess.cs](src/GameAccess.cs) |
| `PlayerManager.GetPlayers()`, `PuckManager.GetPucks()` | static `PlayerRegistry`, `PuckRegistry` | called directly; `GameAccess.GetSpawnedPlayers()` |
| `EventManager.AddEventListener("Event_...", dict)` | `EventManager.Subscribe<T>(Action<T>)` with typed messages (`LevelSpawned`, `PlayerBodySpawned`, `PlayerGameStateChanged`, `ClientConnectedToServer`, ...) | each subscriber |
| `body.Stamina.Value`, `body.IsSliding.Value` (public network variables) | get-only properties over private variables | reads use the property, writes use `SetStamina` / `SetSpeed` / `SetIsExtendedLeft` / `SetIsExtendedRight` |
| `DashLeft()` / `DashRight()`, `TwistLeft()` / `TwistRight()`, `OnSlip`, `OnFall`, `OnStandUp`, `HandleInputs` | private `Dash(float)`, `Twist(float)` (-1 left, +1 right), `Slip`, `Fall`, `StandUp`, `ApplyInputs` | patches retargeted; calls go through `GameAccess` |
| `Server_OnCollisionDeferred` | `Server_OnImpactReported` | [StickOnBodyCollisions.cs](src/StickOnBodyCollisions.cs) |
| `GetInstanceID()` (int) | `GetEntityId()` (`EntityId`) | every id table in the mod |
| `GoalController.Awake`, `PuckManager.Server_SpawnPucksForPhase`, `PuckManager.AddPuck` | `Goal.Awake`, `PuckManager.OnPucksForPhaseSpawnRequested`, `PuckRegistry.Add` (from `Puck.OnNetworkPostSpawn`) | [SmallPatches.cs](src/SmallPatches.cs) |
| `BaseGameMode.OnGameStateChanged(old, new)`, `StandardGameMode.OnGoalScored` | `HandleGameStateChanged`, `HandleGoalScored` | [GoalNetTweaks.cs](src/GoalNetTweaks.cs), [GoalScoredSpeedPatch.cs](src/GoalScoredSpeedPatch.cs) |
| `ReplayPlayer`, string replay event names | `ReplayPlayback`, `ReplayEventType` enum | [ReplayLegPads.cs](src/ReplayLegPads.cs) |
| `UIManager.UIDocument`, `.Chat`, `.MainMenu`, `.PauseMenu` | `UIManager.RootVisualElement`; views are components on the UIManager object | `GetView<T>()` in `GameAccess` |
| writing `UIState.IsMouseRequired` | `UIState` is rebuilt by UIManager every frame | `UiInputHold` (a prefix on the `GlobalStateManager.UIState` setter) |
| `UIManager.OnAllChatActionPerformed` / `OnTeamChatActionPerformed` | `UINavigator.RequestChatInput` | [DashFall.ChatSuppress.cs](src/DashFall.ChatSuppress.cs) |
| `NetworkingUtils` | `NetworkUtils` | `src/Net/` |
| `AdminManager.IsSteamIdAdmin(steamId)` | `IsServerAdmin(clientId, steamId)` | [AdminConfigEditor.cs](src/AdminConfigEditor.cs) |
| `Stick.Server_Teleport` | removed, nothing teleports | patch removed |
| stamina rounded to its replicated byte on every change | stamina kept exact on the server | `StaminaRounding` in `GameAccess`, [StaminaPatch.cs](src/StaminaPatch.cs) |

**Events for other mods.** The beta has no string-keyed events, so named events shared between mods (`Event_OnDive`, `oomtm450_ruleset`, `Event_CompetitiveAdjustments_OnArenaSync`) travel as `KeyValuePair<string, Dictionary<string, object>>`: the key is the old event name, the value the old payload. `ModEvents` in [GameAccess.cs](src/GameAccess.cs) wraps this with `TriggerEvent`, `AddEventListener` and `RemoveEventListener`, and is the same helper on the same channel as `Codebase.ModEvents` in the `beta` branch of the Ruleset mods, whose Ruleset and Stats mods listen for `oomtm450_ruleset` (`dive` + `duration`) and `Event_CompetitiveAdjustments_OnArenaSync` (`ArenaScaleWorldX/Y/Z`, `ArenaOffsetX/Y/Z`) through it.

**What has been checked.** The mod compiles against the beta assemblies, every Harmony patch in the built DLL resolves against them (target method declared on the patched type, parameter names and types, `___field` injections), and every name looked up by reflection exists. Each patched game method was compared with its B1231 body. None of it has been run in the game, so prefab-level assumptions (child object names such as `Goal Post Collider`, the UI root's layout, the asset bundles built with the older Unity) still need an in-game pass.

**Crouch trace.** `DebugCrouchTrace` (CompTweaks, off by default) is a diagnostic for a crouch that is slow to stand back up. It changes nothing in play. When on, the server logs lines tagged `[COMPADJUST][CrouchTrace]` for each player: every slide input change with how long it was held, how long the body then took to reach standing height again (`standing again`, or `STILL LOW` if it has not after 0.6 s), a `STOPPED RISING` line when the body stops short of standing, listing every collider around it, whose it is and whether physics lets the two touch, a `rise profile` line after every slide release, with the height, vertical speed, flat speed, drag, the vertical acceleration the game's hover and gravity do not account for (`extra`), held keys, body state, the puck and anything the body touches every 0.05 s for 1.2 s or until the next slide input, every tilt past the upright threshold, every slip with the call chain that asked for it, and how long balance took to recover ([CrouchTrace.cs](src/CrouchTrace.cs)).

**Stamina trace.** `DebugStaminaTrace` (CompTweaks, off by default) is a diagnostic for a stamina regeneration rate that seems to have no effect. It changes nothing in play. When on, the server logs lines tagged `[COMPADJUST][StaminaTrace]`: `rates written` each time the stamina values go onto a body (at spawn, and on `/reload` or an admin edit), with which prefab the body is, the rate asked for, the rate the body then really holds, and whether the CompTweaks section is on; and `recovered` for every stretch of a second or more in which a player is not sprinting and the bar is not full, with how far the bar moved, in how much game time and real time, what the body's rate should have added, what was added, and what drains took off in the same stretch ([StaminaTrace.cs](src/StaminaTrace.cs)).

**Speed trace.** `DebugSpeedTrace` (CompTweaks, off by default) is a diagnostic for a skater that loses too much speed after letting go of sprint. It changes nothing in play. When on, the server logs lines tagged `[COMPADJUST][SpeedTrace]`: `sprint OFF` the tick a player stops sprinting, with the speed, the inputs the server holds and every value the game's movement runs on for that body (caps, acceleration, drags, rigidbody damping); then one line every half second for four seconds with the speed, its change, how much of the change the game's own drag and acceleration account for, and how much they do not ([SpeedTrace.cs](src/SpeedTrace.cs)).

**Slash trace.** `DebugSlashTrace` (CompTweaks, off by default) is a diagnostic for a stick that can still be slashed where it should not move. It changes nothing in play and only logs while `SlashDisabled` is on. The server logs lines tagged `[COMPADJUST][SlashTrace]`: once per stick, how it was measured (length from knob to blade tip, where the immovable part ends, its colliders, its rigidbody's collision detection mode); then, at most every five seconds for a stick that was struck on its immovable part, in how many physics steps it was not moved, in how many it was moved anyway and by how much, how many of those were put back, and how many were left alone because the stick also touched something that may move it (ice or boards, puck, a body, the movable part of a stick) or because the prediction the put-back relies on is not trusted ([Slash.cs](src/Slash.cs)).

## Configuration

### Server config

Path: `Puck/Plugins/CompetitiveAdjustments/CompetitiveAdjustments.json`. Single nested JSON with four sections:

- `Dashfall`. Movement, dive, dash, stamina, feature flags ([DashfallConfig](src/ServerConfig.cs)).
- `CompAdjust`. Arena, goals, sticks, torso, ball mode, free blade, etc. ([CompAdjustConfig](src/ServerConfig.cs)).
- `CompTweaks`. Physics tuning (turns, accel, max speed, drag) ([CompTweaksConfig](src/ServerConfig.cs)).
- `CompetitiveSkating`. Lateral skating and carve ([CompetitiveSkatingConfig](src/CompetitiveSkating.Config.cs)). Off unless `EnableCompetitiveSkating` is true.

JSON line comments (`// ...`) are stripped on load.

#### End-zone glass ramp

`ArenaScaleY` makes the whole rink taller: boards, glass, goals and ceiling together, by one factor everywhere. The glass ramp is the other thing a real rink does, which is taller glass behind the nets only. Three `CompAdjust` fields, all needing `EnableArenaTweaks`:

- `EndGlassExtraHeight`. How much taller the glass is at the end boards, in world units, applied on top of `ArenaScaleY`. `0` (the default) is the off switch, and the only one: at `0` the feature does not run at all, whatever the two positions below are set to. The glass, its dividers and the barrier collider are left exactly as they are, and the sync message to clients is the same bytes as before the feature existed. The rink is not built to real-world scale, so pick the value against the glass height the log reports rather than converting 2 ft.
- `EndGlassRampStartZ`. Distance from centre ice, along the length of a vanilla rink, where the glass starts to rise. Defaults to `29.1`, measured on the stock rink. `0` means work it out instead: 69% of the way to the end boards, which is where the end-zone faceoff dots are on an NHL sheet.
- `EndGlassRampEndZ`. Distance from centre ice where the full height is reached. Defaults to `30.4`. `0` means the end boards.

Both positions are vanilla-rink numbers and follow `ArenaScaleZ` on their own. The rise is linear in distance along the rink, so it carries round the corners and is at full height along the whole end wall. The boards do not move: the glass is stretched from its bottom edge.

The dividers between panes grow with the glass. They are not named after it, so they are recognised by shape instead: anything inside the rink that reaches into the ramped part and whose top edge sits at the top of the glass is treated as a fitting and stretched the same way. The log names what was picked up.

Clients see it because the glass is redrawn from a deformed copy of its mesh ([ArenaEndGlass.cs](src/ArenaEndGlass.cs)). Servers enforce it with a wedge collider parented on top of the game's `Barrier Collider`, so it follows that object when the Ruleset mod lowers it; while the barrier is still at full height the wedge is up at the ceiling and changes nothing. The values travel as an optional tail on `PPKB/GoalTweaks`, so a client that predates the feature keeps its arena resize and simply draws normal glass.

Look for the `End glass:` lines in `Logs\Puck.log`. They state which renderers were treated as glass, the glass height and ramp positions that were used, and whether the collider was built. If no glass is found the log lists what is under the level root instead. With the ramp on, `ArenaVisualMode` `batchroot` draws the arena through the `drawmesh` path, because a batch root can move vertices but not reshape them.

#### Goalie blocker and glove

Two separate `CompTweaks` features in one file ([GoalieGloveBlocker.cs](src/GoalieGloveBlocker.cs)). Each has its own switch and its own fields, and either can be on without the other. With both off nothing is built and the game is vanilla.

Blocker, an upright board on the stick hand, in front of the stick. It is fixed to the stick: its face looks out square to the stick's line over the ice, which is forward with the stick where it starts, and it stays on that same side of the stick wherever the stick goes. Swing the stick round to the other side and the board comes round with it, to behind the stick. Sizes and offsets are metres in the board's own axes:

- `EnableGoalieBlocker`. Off by default.
- `GoalieBlockerSizeX/Y/Z`. Default `0.28, 0.52, 0.12`. X is the width, Y the height, Z the thickness. Keep Z at 0.1 or more: a thinner board lets a fast puck through between two physics steps.
- `GoalieBlockerOffsetX/Y/Z`. From the shaft target, default `-0.10, -0.08, 0.10`. X is along the stick's line over the ice: positive toward the knob, negative toward the blade. Y is up, so a negative Y lowers the blocker. Z is out of the board's face, and is what puts it in front of the stick rather than on it.
- `GoalieBlockerTilt`. Degrees, `-90..90`, default `15`. Leans the board about its own face. Positive carries its top toward the blade's side, which is to the left for a goalie whose blade rests on the left; negative leans it the other way; `0` is dead upright.

Glove, a mitt on the other hand, held out to that side of the goalie like a hand. Sizes and offsets are metres in the goalie's own axes:

- `EnableGoalieGlove`. Off by default.
- `GoalieGloveSizeX/Y/Z`. Default `0.28, 0.50, 0.14`. X is the width, Y the height, Z the thickness front to back.
- `GoalieGloveOffsetX/Y/Z`. Default `0.65, -0.05, 0.30`: where the glove sits with the stick at its starting aim. X is outward from the goalie's centre line, toward the glove's own side. Y is up from the height of the stick positioner's aim pivot. Z is forward from the centre line. A negative X puts the glove on the blocker's side.
- `GoalieGloveReachUp`, `GoalieGloveReachDown`. `0..1.5` metres, default `0.45` and `0.70`. How far the glove rises with the stick lifted as far as it goes, and how far it drops with the stick pulled all the way down. In between it moves in proportion to how far the aim has gone toward that limit.
- `GoalieGloveReachOut`. `0..1.5` metres, default `0.35`. How far the glove moves straight out to its own side with the stick aimed as far out to that side as it goes. The stick starts only about 12 degrees short of that limit, so it is a short push of the aim.
- `GoalieGloveSwing`. `0..1`, default `0.5`. The fraction of the stick's sweep toward the other side that the glove's arm turns by. The glove itself does not turn with it: its face always points the way the goalie faces. Capped at 30 degrees whatever this is set to, so the glove stays on its own side with the stick all the way across. With this and all three reaches at `0` the glove stays at its offset whatever the stick does.

Which hand is which. A stick whose aim rests to the left has its blade out to the left and its top hand on the right, so the blocker is on the right and the glove on the left. The other handedness is the mirror image. The side is read from the starting aim the game itself uses.

Default sizes. The blocker is the NHL's largest legal one, 8 by 15 inches (0.20 by 0.38 m), times 1.4, because the game's goalie is built larger than life and a true-size board looked small on it. The glove is an NHL catching glove, 18 inches from heel to tip and about 9.5 across (0.46 by 0.24 m), times 1.1. Both were settled by eye from screenshots, not measured, and so were the three reaches: to change the overall size, scale all three numbers of a size together.

Sizes are clamped to `0.02..1` and offsets to `-1.5..1.5`. Every field applies to goalies already on the ice on `/reload` or an admin editor save. These numbers changed meaning several times up to config version 39, so a file written by versions 33 to 38 has its blocker and glove sizes, offsets and `GoalieGloveSwing` reset to the defaults on load, with a log line saying so. The two switches are kept.

How they are linked to the stick. The game's `StickPositioner` rotates an aim pivot by the stick aim input and from it places a blade target and a shaft target, which the stick's two handles are then pulled toward. It does this on every peer, not only the server. The blade target is also turned to the rotation the stick is pulled into. Each tick the blocker is placed on the shaft target, upright, facing along that rotation's level sideways direction, and the glove is moved by how far the aim pivot has turned from the starting aim: up or down for its pitch, straight out for yaw toward its own side, and its arm round by a fraction of yaw toward the other side. Both therefore move on every peer with no networking of their own, the same way leg pads do. The stick lags its targets, so the blocker is where the stick is being aimed, not exactly where the stick is at that instant.

How they collide. Each is a box collider that joins the goalie's own rigidbody, and copies its layer, tag, physics material and contact flags from one of that goalie's leg pad colliders, so the puck and other players' sticks treat it as a pad. The goalie's own stick passes through both. The mitt is drawn as an ellipsoid inside its box; the puck hits the box. A swinging glove or blocker deflects the puck but adds no swing of its own to it, as with pads. Neither is ever placed into the ice: one that would dip below the surface is lifted until it clears, so a low glove cannot jack the goalie up.

How they look. Code-built shapes in the team colour, using the leg pads' own material. If first person hides the pads it hides these too. The goalie wearing them sees their own pair at 50% opacity, so the play shows through; everyone else sees them solid. Switching the pad material to blended drew fully solid in game, so that copy uses the shader the game itself fades players with, the one a goalie sees opponents in the crease through. If that material cannot be reached it falls back to a flat unlit shader, and the client's `Logs\Puck.log` has one `Goalie glove/blocker: ... your own glove and blocker are drawn ...` line saying which was used.

Limits:

- Replays record where each stick was, not where it was aimed. In a replay the blocker is therefore placed from the replayed stick itself, and the glove from the aim worked back out of where that stick's blade is. The glove's replayed position is close to the live one, not identical: the stick trails its aim and gets knocked about, and the glove follows the stick there.
- When the game fades a player's model (its `MeshGhoster`), these do not fade with it: that fade only covers what is drawn under the player mesh, and these hang on the stick positioner.
- The extra colliders shift the goalie's centre of mass and inertia slightly. The server logs the before and after values once.
- A client older than mod build 7 has no handler for the sync message and draws neither, so a server with either switch on asks such a client to update.

The first time either is built, the server logs one `Goalie glove/blocker built from a leg pad on layer ...` line in `Logs\Puck.log`, naming the layer the pads are on and what it collides with. A warning follows it if the stick's aim ray cast can see that layer, which would make the stick aim at the goalie's own hands.

### Client config

Per-user file owned by `DashFallMod.Client.DashFallConfigLoader`. The toggle UI writes back on every change.

**Press F4 to open it.** The key is hardcoded and toggles the panel; ESC closes it. There are no on-screen buttons: the panel used to be reached through the shared Ponce mod-menu hub, and that entry point was removed, so [ModMenuHub.cs](src/ModMenuHub.cs) is still in the tree only because the other Ponce mods ship the same file. This mod no longer registers with it, which means its copy can never become the hub's primary runner. F4 was chosen because the rest of the family already had its own key: OWP is F1, MOTD is F2, MaxPractice is F3.

**CURVE tab.** Shown between GOALIE and SERVER, for the Curved Stick mod, and only while that mod is loaded: the mod itself is looked for among the loaded assemblies (not its Workshop entry), and without it the tab is not in the strip. It has sliders for the heel, middle, toe and tip curve of the skater stick, the three goalie curves, and the blade length, over a live top-down drawing of the blade. The values are Curved Stick's own (`ClientConfig`, read and written through [CurvedStickBridge.cs](src/CurvedStickBridge.cs) by reflection, so this mod builds and runs without it and the tab then only says so), and nothing is sent until SAVE & APPLY. Typing `/curveui` in chat opens the panel straight on this tab; the command is handled on the client and is not sent to the server. There is no separate window or hotkey for it.

Notable client-side options:

- `FreeBladeSpinLockEnabled{Skater,Goalie}`, `FreeBladeSpinMin{Skater,Goalie}`, `FreeBladeSpinMax{Skater,Goalie}`. **Per role since client config version 2**, edited on the SKATER and GOALIE tabs rather than in SETTINGS, because a goalie holding an angle across the crease and a skater carrying the puck are not asking the same thing of the blade. Which pair applies is decided from `Player.Role` on the input itself, so a position change takes effect on the next input. An older config is migrated once by copying its single pre-split setting onto both roles, so a deliberate choice is not reset. **Both roles are on by default at +/-4, which is vanilla's own blade range**, so a stock client plays like vanilla even on a server running FreeBlade. Free spin is opt-in: turn the lock off, or widen the range with the two-handled slider, which reaches +/-127. Because the default range is exactly vanilla's limit, leaving the lock on means FreeBlade has no visible effect. That is intended, not a bug; it is the same behaviour once reported as "the blade locks at max twist", now a stated default with a switch next to it.

  The two settings are not the same knob at different strengths. Widening the range still clamps, and +/-127 is as far as it goes, because `BladeAngleInput` travels the wire as an `sbyte`; at 12.5 degrees per step that is about four and two fifths turns from centre and then the blade stops. Turning the lock **off** wraps the value instead, so the blade turns without end. The rollover is 144 steps, exactly five turns, so it lands on the same pose and nothing jumps on screen (`BladeSpinWrap` in [StickAnglePatch.cs](src/StickAnglePatch.cs)).

  Wrapping does cost something on clients that do not have the mod, and it is worth knowing before turning the lock off. They clamp whatever they receive to vanilla's +/-4, so under the old behaviour, where the value ran to 127 and stopped, they saw the blade sit steady at +4. Under wrapping the value sweeps the whole period, so they see it hold at one bound, flip to the other, and sweep back, once per rollover. Modded clients see the real spin.

  Endless is not the same as unlimited. Neither setting bounds how FAST the blade turns, which is the part a free spinning wheel exploits, and that is what stick spin fatigue above limits. It is a server setting, so the lock and the range stay the client's own choice.
- `EnableSprintShoulderTrail` plus the trail time, width, colour and opacity fields. Colour and opacity are edited together in one picker row.
- `EnableClientDebug`. Turns on debug logging and reveals the debug-only rows below it (`ShowArenaClipBrushes`, `ShowPlayerClipBrushes`, the version-popup preview). Turning it off also retracts any clip brushes that were showing.

The minimap is always rescaled to match the arena and has no toggle: the map normalises dots against `UIMinimap.Bounds`, which follows the arena scale, so a vanilla minimap on a resized rink simply puts the dots in the wrong place. It is a no-op on a vanilla rink and on a vanilla server.

Puck scale, the goalie leg pad offset and the goalie leg pad scale are server state. They live in the client config as sync slots only, are not persisted, and have no settings rows. The goalie blocker and glove are server state too: a client holds what the server last sent in memory only, and has neither until the server sends it.

### Server to client sync

When a client connects, `DashFall.ServerBridge` sends `PPKB/GoalTweaks` (arena and goal config) and `Tweaks.PluginCore` sends `CPT_sync_padscale` (goalie leg pad scale, three floats) and `CPT_sync_gloveblocker` (goalie blocker and glove: two switches and seventeen floats) followed by `CPT_sync_config` (physics plus companion-visible flags) via Netcode `CustomMessagingManager`. Receipt of `PPKB/GoalTweaks` flips `_hasSyncedTweaks=true` on the client. This is the single gate that authorises the client to apply server-side state. Clients without this gate stay fully vanilla.

## Vanilla server safety

The plugin actively detects "joined a server without this mod" and stays inert:

- **Bounds patch** ([src/ArenaTweaks.cs:1572](src/ArenaTweaks.cs#L1572)). `EnsurePatched` is never reached; no Harmony prefix on `EncodeSynchronizedObject`/`DecodeSynchronizedObjectData` is installed. One-shot diagnostic log on first skip.
- **Arena visuals, goal scaling, audio reverb** ([src/GoalNetTweaks.cs:295](src/GoalNetTweaks.cs#L295)). `RefreshAll` distinguishes "host using local config" from "unsynced client" and forces both `enabled` and `arenaEnabled` to `false` in the unsynced-client case.
- **Minimap** ([src/DashFall.ClientRunner.cs:233](src/DashFall.ClientRunner.cs#L233)). Routes through `GoalNetTweaks.TryGetEffectiveArenaScale`, which returns `false` when not synced and a non-host. The minimap tracks the world ground plane (X = width, Z = length). Because the arena prefab carries a default 90 degree X rotation (`ArenaRotX = 90`), the config field `ArenaScaleY` scales world-Z length and `ArenaScaleZ` scales vertical height, so the minimap length is driven by `ArenaScaleY` (not `ArenaScaleZ`).

`OnClientStopped` clears the synced flag and tears down the bounds patch so the next connection starts from a clean state.

## License

No license file is checked in.

## Authors and credits

See git history. The chunked sync design was adapted from the OpenWorldPracticeMod authors.
