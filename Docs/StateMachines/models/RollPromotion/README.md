# Roll promotion

This model covers the online promotion omitted by QuasarCluster. The home
Host runs the main relay and storage service. The remote Host has a relay.
`staged` records the candidate attachments. `Lose` removes one before
`ClusterRollService.ConfirmCoreAsync` checks the Hosts. `Confirm` represents
the Registry decision. `Promote` maps to `DeploymentActivation.PromoteCandidateAsync`,
including replay. `promoted` records the Hosts that have switched attachments.
`catalog` records the service specs returned to Quasar for each Host.
Before.cfg reproduces the lost specs. Main.cfg retains them.

The model assumes unchanged service specs and no concurrent restaging after
the check. It covers partial completion and retries, not network timing.
