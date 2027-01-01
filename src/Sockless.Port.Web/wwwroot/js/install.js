// Lets a phone or computer install this as an app. See sw.js for what it keeps.
if ('serviceWorker' in navigator && window.isSecureContext)
  navigator.serviceWorker.register('/sw.js').catch(() => {}); // a certificate that the browser doesn't trust
