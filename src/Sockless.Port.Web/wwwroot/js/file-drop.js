// Sockless Port: files dropped anywhere on a file browser's folder go into its upload form.
// Nothing is sent until Upload is clicked, so "Replace files that already exist" can be ticked first.
(() => {
  'use strict';

  SocklessPort.component('[data-file-drop]', (zone) => {
    const input = zone.querySelector('input[type=file]');
    const status = zone.querySelector('[data-file-drop-status]');
    // No form: the folder is read-only, or the user may not change it.
    if (!input || !status) return null;

    const say = (text, isError) => {
      status.textContent = text;
      status.classList.toggle('error', isError);
    };
    const highlight = (on) => zone.classList.toggle('is-dropping', on);
    // Dragged links and text aren't for the form.
    const hasFiles = (event) => event.dataTransfer?.types.includes('Files');

    const over = (event) => {
      if (!hasFiles(event)) return;
      event.preventDefault();
      event.dataTransfer.dropEffect = 'copy';
      highlight(true);
    };
    const leave = (event) => {
      if (!zone.contains(event.relatedTarget)) highlight(false);
    };
    const drop = (event) => {
      if (!hasFiles(event)) return;
      event.preventDefault();
      highlight(false);
      if (input.form.matches('[data-busy]')) return;

      // A dropped folder looks like a file, but can't be read as one.
      const folder = [...event.dataTransfer.items].map((item) => item.webkitGetAsEntry?.()).find((entry) => entry?.isDirectory);
      if (folder) {
        say(`${folder.name} is a folder, and only files can be uploaded. Nothing was added.`, true);
        return;
      }
      const files = event.dataTransfer.files;
      if (files.length === 0) return;
      input.files = files;
      say(`${files.length === 1 ? files[0].name : `${files.length} files`} ready. Click Upload to send.`, false);
      input.form.querySelector('button[type=submit]')?.focus();
    };
    // Choosing files by hand replaces the dropped ones.
    const change = () => say('', false);

    zone.addEventListener('dragenter', over);
    zone.addEventListener('dragover', over);
    zone.addEventListener('dragleave', leave);
    zone.addEventListener('drop', drop);
    input.addEventListener('change', change);
    return () => {
      zone.removeEventListener('dragenter', over);
      zone.removeEventListener('dragover', over);
      zone.removeEventListener('dragleave', leave);
      zone.removeEventListener('drop', drop);
      input.removeEventListener('change', change);
    };
  });
})();
