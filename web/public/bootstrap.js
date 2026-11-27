if (window.location.protocol === 'file:') {
  document.getElementById('workspace').hidden = true;
  document.getElementById('local-file-help').hidden = false;
} else {
  const entry = document.createElement('script');
  entry.type = 'module';
  entry.src = './app.js';
  document.head.append(entry);
}
