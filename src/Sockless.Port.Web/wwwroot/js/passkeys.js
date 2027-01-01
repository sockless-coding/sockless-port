// Passkeys: sign in with the fingerprint, face or PIN of a device. A form with data-passkey asks the browser for one before it is
// sent: "get" to sign in, with the options from data-options-from, or "create" to add one, with the options in data-options.
(() => {
  const toBytes = text => Uint8Array.from(atob(text.replace(/-/g, '+').replace(/_/g, '/')), c => c.charCodeAt(0));
  const toText = buffer => btoa(String.fromCharCode(...new Uint8Array(buffer))).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');

  // Not at an IP address: a passkey belongs to a name.
  const isPossible = window.isSecureContext && 'PublicKeyCredential' in window && !/^(\d+\.){3}\d+$|^\[/.test(location.hostname);

  // By hand, because older browsers can't translate these, and some password managers do it wrong.
  const read = options => {
    options.challenge = toBytes(options.challenge);
    if (options.user) options.user.id = toBytes(options.user.id);
    for (const list of [options.allowCredentials, options.excludeCredentials]) list?.forEach(one => { one.id = toBytes(one.id); });
    return options;
  };
  const write = credential => {
    const { response } = credential, answer = { clientDataJSON: toText(response.clientDataJSON) };
    if (response.attestationObject) {
      answer.attestationObject = toText(response.attestationObject);
      answer.transports = response.getTransports?.() ?? [];
    } else {
      answer.authenticatorData = toText(response.authenticatorData);
      answer.signature = toText(response.signature);
      if (response.userHandle) answer.userHandle = toText(response.userHandle);
    }
    return JSON.stringify({
      id: credential.id, rawId: toText(credential.rawId), type: credential.type, response: answer,
      authenticatorAttachment: credential.authenticatorAttachment ?? undefined, clientExtensionResults: credential.getClientExtensionResults(),
    });
  };

  const optionsFor = async form => {
    if (form.dataset.options) return JSON.parse(form.dataset.options);
    const answer = await fetch(form.dataset.optionsFrom, { method: 'POST', body: new FormData(form) });
    if (answer.redirected) return location.assign(answer.url), new Promise(() => {}); // too many attempts; that page says so
    if (!answer.ok) throw new Error(`Error ${answer.status}`);
    return answer.json();
  };
  const explain = (error, isNew) =>
    error.name === 'InvalidStateError' ? 'This device already has a passkey for you.'
      : error.name === 'NotAllowedError' ? `No passkey was ${isNew ? 'made' : 'used'}. Try again${isNew ? '' : ', or sign in with your password'}.`
      : error.name === 'SecurityError' ? "Passkeys don't work at this address."
      : "That didn't work. Load the page again and try once more.";

  const ask = async form => {
    const isNew = form.dataset.passkey === 'create', problem = form.querySelector('[data-passkey-problem]'), button = form.querySelector('[type=submit]');
    problem.hidden = true;
    button.disabled = true;
    try {
      const publicKey = read(await optionsFor(form));
      form.elements.credential.value = write(await (isNew ? navigator.credentials.create({ publicKey }) : navigator.credentials.get({ publicKey })));
      button.disabled = false;
      form.requestSubmit();
    } catch (error) {
      button.disabled = false;
      problem.textContent = explain(error, isNew);
      problem.hidden = false;
    }
  };
  // First of all, before htmx sends the form.
  document.addEventListener('submit', event => {
    const form = event.target;
    if (!form.dataset.passkey || form.elements.credential.value) return;
    event.preventDefault();
    event.stopImmediatePropagation();
    ask(form);
  }, true);

  const start = () => document.querySelectorAll('[data-passkey-when]').forEach(part => { part.hidden = (part.dataset.passkeyWhen === 'possible') !== isPossible; });
  document.addEventListener('htmx:afterSwap', start);
  document.addEventListener('htmx:historyRestore', start);
  start();
})();
