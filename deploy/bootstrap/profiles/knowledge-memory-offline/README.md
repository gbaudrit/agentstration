# Offline Knowledge and Store example

Start the Development host with a fresh disposable data directory. Apply the `development` profile, then apply `knowledge-memory-offline` at Instance scope. The profile first configures a Storage from the built-in local StorageType. The Store profile references that Storage.

The profile publishes `investigation-content@1.0.0`, allocates `common-documentation` from that publication and publishes `investigations@1.0.0`. The local binding borrows the common Store. Each admitted occurrence can provision its own observations Store under the same exact profile. The observations policy is durable, so completing a Run leaves its Store available under the explicit retention policy.

Reapply the same profile at Instance scope. The review should report the existing definitions, publications and binding as already applied. Restart the host on the same data directory to verify retained state. Use a new disposable directory when testing a fresh installation. An independently seeded installation has a different installation identity.
