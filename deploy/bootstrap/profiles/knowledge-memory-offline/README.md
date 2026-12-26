# Offline Knowledge and Store example

Start the Development host with a fresh disposable data directory. Apply the `development` profile, then apply `knowledge-memory-offline` at Instance scope. The profile first configures a Storage from the built-in local StorageType. The Store profile references that Storage.

The profile publishes `investigation-content@1.0.0`, allocates `common-documentation` from that publication and publishes `investigations@1.0.0`. The local binding borrows the common Store. Each admitted occurrence can provision its own observations Store under the same exact profile. The observations policy is durable, so completing a Run leaves its Store available under the explicit retention policy.

The `reference-feed` unit refers directly to `investigation-reference`. Its published acquisition Flow returns an empty artifact list deterministically. Start a local AWP Worker, then start an acquisition from this Data Source in the Instance context. The Core runs the Flow in the Instance's operational Workspace. The source uses no upstream service or Store. The profile also publishes a direct-result Projection on this input and approves the documentation unit's `list` operation. [Starting a local Worker](../../../../README.md#run-locally)

Reapply the same profile at Instance scope. The review should report the existing definitions, publications and binding as already applied. Restart the host on the same data directory to verify retained state. Use a new disposable directory when testing a fresh installation. An independently seeded installation has a different installation identity.


Apply `knowledge-memory-agent` after this profile to configure the investigation
Agent. The companion profile uses the Instance model profile `reasoning-default`
and Runtime profile `maf-builtin`. Select exact profiles available on the target
installation when adapting the example. It pins the documentation Tool offer and
a private notes Store profile. Run admission provisions the contextual notes
Store when the Runtime Run and its initiator are available.
