namespace Cpt.Core.Configuration;

/// <summary>
/// What gets published (YAML section <c>publish</c>, ticket #88): the publish-defaults
/// surface — which sensor kinds reach the stdout table, the per-sensor debug lines, the
/// MQTT state publisher and the Home Assistant discovery configs. The DEFAULT publish
/// set is <b>{aliased hardware sensors} ∪ {calculated sensors}</b> (the maintainer's
/// stated default): raw UNALIASED hardware sensors are OFF by default and can be turned
/// back on later (<c>hardware: true</c>); calculated sensors (the formula's overall,
/// #84/#87) are ON.
/// <para>
/// <b>The <see cref="Hardware"/> toggle governs the RAW (unaliased) sensors only:</b>
/// aliased hardware sensors ride <see cref="Aliases"/> — publishing them again under
/// <c>hardware</c> would double-publish (the same sensor twice per cycle), so a sensor
/// that the alias map claims is decided by <see cref="Aliases"/> alone, whatever
/// <see cref="Hardware"/> says. Alias membership is the sensor's CURRENT key (post
/// <c>topic_key</c> override — the same key view the formula resolver sees).
/// </para>
/// <para>
/// <b>No <c>estimated:</c> toggle</b> (maintainer decision, Dec 29): estimated values
/// (the loss-model fixed watts, <see cref="EstimationOptions"/>) feed the formula only
/// and are never published as individual sensors — a future slice may add the toggle.
/// There is deliberately no key for it here.
/// </para>
/// </summary>
public sealed class PublishOptions
{
    /// <summary>
    /// Whether the RAW (unaliased) hardware sensors are published. Default <c>false</c>:
    /// the default publish set carries only the aliased hardware sensors + the calculated
    /// ones; <c>true</c> turns the raw sensors back on ("can be turned on later"). Aliased
    /// sensors are NOT governed by this toggle (they ride <see cref="Aliases"/> — no
    /// double-publish).
    /// </summary>
    public bool Hardware { get; set; } = false;

    /// <summary>
    /// Whether the hardware sensors mapped in the <c>aliases</c> section (#83) are
    /// published. Default <c>true</c>: the aliased sensors are part of the default
    /// publish set. Aliasing never renames or removes a sensor (additive, #83) — this
    /// toggle only decides whether the aliased readings publish.
    /// </summary>
    public bool Aliases { get; set; } = true;

    /// <summary>
    /// Whether the calculated sensors (the formula's overall, <c>calculated.*</c> keys —
    /// #84/#87) are published. Default <c>true</c>: the overall is part of the default
    /// publish set.
    /// </summary>
    public bool Calculated { get; set; } = true;
}
