import { useState, type FormEvent } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { api, ApiError, type Role, type UserItem } from "../api";
import { useSession } from "../session";
import { ago } from "../format";
import { Badge, Button, Dialog, ErrorNote, Field, fieldClass, inputClass, Loading, PageHeader, Panel, Table, Td, useToast, type Tone } from "../components/ui";

const ROLES: { value: Role; label: string; sees: string }[] = [
  { value: "administrator", label: "Administrator", sees: "Everything, including users" },
  { value: "finance", label: "Finance", sees: "Spend, budgets and keys" },
  { value: "security", label: "Security", sees: "Guardrails, policies and audit" },
];

const STATUS: Record<UserItem["status"], { tone: Tone; label: string }> = {
  active: { tone: "green", label: "Active" },
  invited: { tone: "indigo", label: "Invited" },
  disabled: { tone: "grey", label: "Disabled" },
};

/** Console users (D-60): invite-only accounts, their roles, and disabling. Administrators only. */
export function UsersPage() {
  const users = useQuery({ queryKey: ["users"], queryFn: () => api<{ items: UserItem[] }>("/users") });
  const [inviting, setInviting] = useState(false);
  const [disabling, setDisabling] = useState<UserItem | null>(null);
  const [cancelling, setCancelling] = useState<UserItem | null>(null);
  const { session } = useSession();
  const toast = useToast();
  const queries = useQueryClient();
  const refresh = () => void queries.invalidateQueries({ queryKey: ["users"] });
  const failed = (title: string) => (e: unknown) => toast({ tone: "red", title, body: (e as Error).message });

  const update = useMutation({
    mutationFn: ({ user, change }: { user: UserItem; change: { role?: Role; disabled?: boolean } }) =>
      api<UserItem>(`/users/${user.id}`, { method: "PATCH", json: change }),
    onSuccess: (u, { change }) => {
      setDisabling(null);
      refresh();
      if (change.role) toast({ tone: "green", title: `${u.name} is now ${change.role}`, body: "Their sessions ended; the new role applies at their next sign-in." });
      else toast({ tone: "green", title: change.disabled ? `${u.name} disabled` : `${u.name} enabled`, body: change.disabled ? "Every session of the account ended." : "They can sign in again." });
    },
    onError: failed("The user was not changed"),
  });
  const resend = useMutation({
    mutationFn: (u: UserItem) => api<{ message: string }>(`/users/${u.id}/invitation`, { method: "POST" }),
    onSuccess: (r, u) => { refresh(); toast({ tone: "green", title: `Invitation to ${u.email}`, body: r.message }); },
    onError: failed("The invitation was not sent"),
  });
  const cancel = useMutation({
    mutationFn: (u: UserItem) => api<void>(`/users/${u.id}/invitation`, { method: "DELETE" }),
    onSuccess: (_, u) => { setCancelling(null); refresh(); toast({ tone: "green", title: `Invitation to ${u.email} cancelled` }); },
    onError: failed("The invitation was not cancelled"),
  });

  const items = users.data?.items ?? [];
  const counts = { active: items.filter((u) => u.status === "active").length, invited: items.filter((u) => u.status === "invited").length };
  return (
    <>
      <PageHeader title="Users" subtitle={`Who can open the console, and with which role · ${counts.active} active, ${counts.invited} invited`}
        actions={<Button variant="primary" onClick={() => setInviting(true)}>Invite user</Button>} />
      <Panel padded={false}>
        {users.isPending ? <Loading /> : users.error ? <ErrorNote error={users.error} retry={() => void users.refetch()} /> : (
          <Table head={["User", "Role", "Status", "Last sign-in", "Sessions", ""]} caption="Console users">
            {items.map((u) => {
              const self = u.id === session?.user.id;
              const locked = !!u.lockedUntil;
              return (
                <tr key={u.id} className="border-t border-slate-100 align-middle">
                  <Td className="min-w-[220px]">
                    <div className="font-medium">{u.name}{self && <span className="font-normal text-slate-500"> (you)</span>}</div>
                    <div className="text-[13px] text-slate-600">{u.email}</div>
                  </Td>
                  <Td className="whitespace-nowrap">
                    {u.demo || self || u.status !== "active" ? <span className="capitalize">{u.role}</span> : (
                      <select aria-label={`Role of ${u.name}`} className={`${inputClass} h-8 pr-7`} value={u.role} disabled={update.isPending}
                        onChange={(e) => update.mutate({ user: u, change: { role: e.target.value as Role } })}>
                        {ROLES.map((r) => <option key={r.value} value={r.value}>{r.label}</option>)}
                      </select>
                    )}
                  </Td>
                  <Td className="whitespace-nowrap">
                    <div className="flex flex-wrap gap-1.5">
                      <Badge tone={STATUS[u.status].tone}>{STATUS[u.status].label}</Badge>
                      {u.demo && <Badge tone="grey" dot={false}>Demo</Badge>}
                      {locked && <Badge tone="amber" title={`Locked until ${new Date(u.lockedUntil!).toUTCString()}`}>Locked</Badge>}
                      {u.invitationEmail === "failed" && <Badge tone="red" title="The invitation email could not be delivered. Check the SMTP settings, then send it again.">Email failed</Badge>}
                    </div>
                  </Td>
                  <Td className="whitespace-nowrap text-slate-700">{u.lastSignInAt ? ago(u.lastSignInAt) : "Never"}</Td>
                  <Td className="num whitespace-nowrap">{u.status === "active" ? u.openSessions : "—"}</Td>
                  <Td className="whitespace-nowrap text-right">
                    {u.status === "invited" && (
                      <div className="flex justify-end gap-2">
                        <Button onClick={() => resend.mutate(u)} busy={resend.isPending && resend.variables?.id === u.id}>Send again</Button>
                        <Button onClick={() => setCancelling(u)}>Cancel</Button>
                      </div>
                    )}
                    {u.status === "active" && !u.demo && !self && <Button onClick={() => setDisabling(u)}>Disable</Button>}
                    {u.status === "disabled" && <Button onClick={() => update.mutate({ user: u, change: { disabled: false } })}>Enable</Button>}
                  </Td>
                </tr>
              );
            })}
          </Table>
        )}
      </Panel>
      <p className="mt-3 text-[13px] text-slate-600">
        Accounts are by invitation only. An invitee proves the address with the emailed link or code and chooses a password.
        Changing a role or disabling an account signs the user out everywhere.
      </p>

      <InviteDialog open={inviting} onClose={() => setInviting(false)} onInvited={(u) => {
        setInviting(false);
        refresh();
        toast({ tone: "green", title: `Invitation to ${u.email}`, body: "The email is on its way. The link and code work for 24 hours." });
      }} />

      <Dialog open={!!disabling} title="Disable this account?" onClose={() => setDisabling(null)}
        footer={<><Button onClick={() => setDisabling(null)}>Keep it</Button>
          <Button variant="danger" busy={update.isPending} onClick={() => disabling && update.mutate({ user: disabling, change: { disabled: true } })}>Disable account</Button></>}>
        <p><strong>{disabling?.name}</strong> ({disabling?.email}) is signed out everywhere at once and cannot sign in or reset the password until an administrator enables the account again.</p>
      </Dialog>

      <Dialog open={!!cancelling} title="Cancel the invitation?" onClose={() => setCancelling(null)}
        footer={<><Button onClick={() => setCancelling(null)}>Keep it</Button>
          <Button variant="danger" busy={cancel.isPending} onClick={() => cancelling && cancel.mutate(cancelling)}>Cancel invitation</Button></>}>
        <p>The link and code sent to <strong>{cancelling?.email}</strong> stop working, and the account is removed.</p>
      </Dialog>
    </>
  );
}

function InviteDialog({ open, onClose, onInvited }: { open: boolean; onClose: () => void; onInvited: (u: UserItem) => void }) {
  const [email, setEmail] = useState("");
  const [name, setName] = useState("");
  const [role, setRole] = useState<Role>("finance");
  const [error, setError] = useState<ApiError | null>(null);
  const invite = useMutation({
    mutationFn: () => api<UserItem>("/users", { method: "POST", json: { email, name, role } }),
    onSuccess: (u) => { setEmail(""); setName(""); setRole("finance"); setError(null); onInvited(u); },
    onError: (e) => setError(e instanceof ApiError ? e : new ApiError(0, "The invitation was not sent.", null)),
  });
  const submit = (e: FormEvent) => { e.preventDefault(); invite.mutate(); };
  const close = () => { setError(null); onClose(); };
  return (
    <Dialog open={open} title="Invite a user" onClose={close}
      footer={<><Button onClick={close}>Cancel</Button>
        <Button variant="primary" type="submit" form="invite-form" busy={invite.isPending} disabled={!email.includes("@") || !name.trim()}>Send invitation</Button></>}>
      <form id="invite-form" onSubmit={submit} noValidate>
        {error && !Object.keys(error.fields).length && <p role="alert" className="mb-4 text-[13.5px] text-red-700">{error.message}</p>}
        <Field label="Email" error={error?.fields.email?.[0]}>
          {(id) => <input id={id} type="email" className={fieldClass} value={email} onChange={(e) => setEmail(e.target.value)} maxLength={254} required />}
        </Field>
        <Field label="Name" error={error?.fields.name?.[0]}>
          {(id) => <input id={id} className={fieldClass} value={name} onChange={(e) => setName(e.target.value)} maxLength={120} required />}
        </Field>
        <fieldset className="mb-2">
          <legend className="mb-1 text-[13px] font-medium text-slate-800">Role</legend>
          <div className="flex flex-col gap-2">
            {ROLES.map((r) => (
              <label key={r.value} className="flex cursor-pointer items-start gap-2.5 rounded-lg border border-slate-200 px-3 py-2 has-[:checked]:border-brand has-[:checked]:bg-brand-50">
                <input type="radio" name="role" value={r.value} checked={role === r.value} onChange={() => setRole(r.value)} className="mt-1" />
                <span><span className="block font-medium">{r.label}</span><span className="text-[12.5px] text-slate-600">{r.sees}</span></span>
              </label>
            ))}
          </div>
        </fieldset>
      </form>
    </Dialog>
  );
}
