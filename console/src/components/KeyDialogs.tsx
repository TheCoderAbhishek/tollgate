import { useState } from "react";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import { api, ApiError, type ApplicationSummary, type IssuedKey } from "../api";
import { Banner, Button, CopyText, Dialog, Field, fieldClass, inputClass, useToast } from "./ui";

/** Create key (S-03): application, name and optional expiry. The secret is shown once, by IssuedKeyDialog. */
export function CreateKeyDialog({ open, onClose, applications, fixedApplication }: {
  open: boolean; onClose: () => void; applications: ApplicationSummary[]; fixedApplication?: string;
}) {
  const [applicationId, setApplicationId] = useState(fixedApplication ?? "");
  const [name, setName] = useState("prod");
  const [expires, setExpires] = useState("");
  const [issued, setIssued] = useState<IssuedKey | null>(null);
  const queries = useQueryClient();
  const create = useMutation({
    mutationFn: () => api<IssuedKey>(`/applications/${applicationId}/keys`, {
      method: "POST", json: { name: name.trim(), expiresAt: expires ? new Date(`${expires}T23:59:59Z`).toISOString() : null },
    }),
    onSuccess: (k) => { setIssued(k); void queries.invalidateQueries(); },
  });
  const close = () => { setIssued(null); create.reset(); setName("prod"); setExpires(""); if (!fixedApplication) setApplicationId(""); onClose(); };
  const appName = applications.find((a) => a.id === (issued?.applicationId ?? applicationId))?.name ?? "";
  const err = create.error instanceof ApiError ? create.error : null;

  if (issued) return <IssuedKeyDialog open={open} issued={issued} application={appName} onClose={close} title="Key created" />;
  return (
    <Dialog open={open} title="Create key" onClose={close}
      footer={<><Button onClick={close}>Cancel</Button><Button variant="primary" busy={create.isPending} disabled={!applicationId || !name.trim()} onClick={() => create.mutate()}>Create key</Button></>}>
      {err && !Object.keys(err.fields).length && <Banner tone="red" title="The key was not created">{err.message}{err.requestId && <p className="mt-1 text-[13px]">Request id <CopyText value={err.requestId} /></p>}</Banner>}
      <Field label="Application">{(id) => (
        <select id={id} className={fieldClass} value={applicationId} disabled={!!fixedApplication} onChange={(e) => setApplicationId(e.target.value)}>
          <option value="">Choose an application</option>
          {applications.map((a) => <option key={a.id} value={a.id}>{a.name} · {a.team.name}</option>)}
        </select>)}
      </Field>
      <Field label="Key name" hint="For example prod, staging or ci. Shown with the prefix, never with the secret." error={err?.fields.name?.[0]}>
        {(id) => <input id={id} className={fieldClass} value={name} maxLength={64} onChange={(e) => setName(e.target.value)} />}
      </Field>
      <Field label="Expires (optional)" hint="The key stops working at the end of this day, UTC." error={err?.fields.expiresAt?.[0]}>
        {(id) => <input id={id} type="date" className={fieldClass} value={expires} min={new Date().toISOString().slice(0, 10)} onChange={(e) => setExpires(e.target.value)} />}
      </Field>
    </Dialog>
  );
}

/** The secret, once: "This key will not be shown again", a copy button and a code sample. */
export function IssuedKeyDialog({ open, issued, application, onClose, title }: { open: boolean; issued: IssuedKey; application: string; onClose: () => void; title: string }) {
  const [copied, setCopied] = useState(false);
  const toast = useToast();
  const copy = () => {
    void navigator.clipboard?.writeText(issued.secret);
    setCopied(true);
    toast({ tone: "green", title: "Key copied", body: "Store it in your secret manager now." });
  };
  return (
    <Dialog open={open} title={title} onClose={onClose} wide footer={<Button variant="primary" onClick={onClose}>I have stored the key</Button>}>
      <Banner tone="amber" title="This key will not be shown again">Copy it now and store it in a secret manager. Tollgate keeps only its hash and the prefix <code className="font-mono">{issued.prefix}</code>.</Banner>
      <p className="mb-1 text-[13px] text-slate-600">Key <b>{issued.name}</b> of <span className="font-mono">{application}</span>{issued.expiresAt && <> · expires {new Date(issued.expiresAt).toUTCString()}</>}</p>
      <div className="mb-4 flex items-center gap-2">
        <input readOnly aria-label="New key secret" value={issued.secret} className={`${inputClass} min-w-0 flex-1 font-mono text-[13px]`} onFocus={(e) => e.currentTarget.select()} data-testid="issued-secret" />
        <Button variant="primary" onClick={copy}>{copied ? "Copied" : "Copy"}</Button>
      </div>
      <p className="mb-1 text-[13px] font-medium">Use it with any OpenAI client</p>
      <pre className="overflow-x-auto rounded-md bg-slate-900 p-3 font-mono text-[12.5px] text-slate-100">{`import os
from openai import OpenAI

client = OpenAI(base_url="${window.location.origin}/v1", api_key=os.environ["TOLLGATE_KEY"])
client.chat.completions.create(model="chat-default", messages=[{"role": "user", "content": "Hello"}])`}</pre>
    </Dialog>
  );
}
