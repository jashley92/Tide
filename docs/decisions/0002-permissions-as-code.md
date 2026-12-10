# 0002. Roles are fixed bundles of permission atoms; AD groups grant roles

- **Status:** Accepted
- **Recorded:** 2026-10-25

## Context

Access comes from Active Directory, and every organization names its groups differently. The app needs a small,
predictable access model that an open-source user can map onto their own groups.

## Decision

- There are four built-in roles: Analyst, Action owner, Reader and Admin (seven since: see the amendment below). Each is a fixed set of `Permission` atoms
  defined in `RoleDefinitions`.
- Authorization policies require a permission claim, never a role.
- Administrators map AD groups to roles in the app. On first run the mappings are seeded from the `RoleMapping`
  configuration.

## Consequences

- Adding a capability means adding a permission and granting it to roles in code, with a test.
- Custom roles aren't supported. If they're needed later, they compose the same atoms.
- The last mapping that grants Admin can't be removed, so the app can't lock itself out.

## Amended 2026-12-10: seven roles

The decision stands; the number of roles grew. Viewer, Visitor and Manager were added the way the Consequences above
say a capability is: new bundles of the same `Permission` atoms, in `RoleDefinitions.SystemRoles`
(`src/Tide.Application/Security/Security.cs`), each with its tests. There are now seven built-in roles:

| Role | Grants |
|---|---|
| Analyst | Triages, writes, presents and sends the brief, and works any action. |
| Action owner | Reads the team edition and works the actions given to their team. |
| Reader | Reads the published, company-wide archive. |
| Administrator (`Admin`) | Every permission, including any added later. |
| Viewer | Reads everything the team does, every action included, and changes nothing but the meeting's notes and attendance. |
| Visitor | Reads the published archive, and a live meeting only while seated in it. |
| Manager | Reads what a Viewer reads, and sees and manages each analyst's record (`ManagePeople`). |

Still no custom roles, and policies still require a permission, never a role. Each role's permissions are in
[architecture/security.md](../architecture/security.md#roles-and-their-bundles), and what each can do in
[INSTALL.md](../INSTALL.md#what-each-role-can-do), which `CapabilitiesTests` keeps in step with the code.

