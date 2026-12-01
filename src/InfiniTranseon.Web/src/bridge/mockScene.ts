/** Paints a stand-in game frame (sky, hills, a character and a dialogue box) for the mock backend. */
export function drawFakeScene(title: string, width: number, height: number): string {
  const canvas = document.createElement('canvas');
  canvas.width = width;
  canvas.height = height;
  const g = canvas.getContext('2d')!;

  const sky = g.createLinearGradient(0, 0, 0, height);
  sky.addColorStop(0, '#2b3a67');
  sky.addColorStop(0.6, '#c06c84');
  sky.addColorStop(1, '#f8b195');
  g.fillStyle = sky;
  g.fillRect(0, 0, width, height);

  g.fillStyle = '#355c7d';
  g.beginPath();
  g.moveTo(0, height * 0.62);
  for (let x = 0; x <= width; x += width / 8) {
    g.lineTo(x, height * (0.55 + 0.08 * Math.sin(x / 140)));
  }
  g.lineTo(width, height);
  g.lineTo(0, height);
  g.fill();

  // character silhouette
  g.fillStyle = '#1d2540';
  g.beginPath();
  g.arc(width * 0.72, height * 0.38, height * 0.07, 0, Math.PI * 2);
  g.fill();
  g.fillRect(width * 0.68, height * 0.44, width * 0.08, height * 0.22);

  // HUD
  g.fillStyle = 'rgba(0,0,0,0.45)';
  g.fillRect(width * 0.03, height * 0.04, width * 0.22, height * 0.06);
  g.fillStyle = '#e8e8e8';
  g.font = `${Math.round(height * 0.03)}px "Yu Gothic UI", "Meiryo", sans-serif`;
  g.fillText('HP ████████ 92', width * 0.045, height * 0.083);

  // dialogue box
  const bx = width * 0.08;
  const by = height * 0.72;
  const bw = width * 0.84;
  const bh = height * 0.22;
  g.fillStyle = 'rgba(10, 12, 24, 0.82)';
  g.strokeStyle = 'rgba(255,255,255,0.6)';
  g.lineWidth = 3;
  g.beginPath();
  g.roundRect(bx, by, bw, bh, 14);
  g.fill();
  g.stroke();
  g.fillStyle = '#ffd479';
  g.font = `bold ${Math.round(height * 0.035)}px "Yu Gothic UI", "Meiryo", sans-serif`;
  g.fillText('モルガナ', bx + 28, by + bh * 0.3);
  g.fillStyle = '#ffffff';
  g.font = `${Math.round(height * 0.038)}px "Yu Gothic UI", "Meiryo", sans-serif`;
  g.fillText('今夜はもう寝ようぜ。明日も早いからな。', bx + 28, by + bh * 0.62);

  g.fillStyle = 'rgba(255,255,255,0.35)';
  g.font = `${Math.round(height * 0.025)}px sans-serif`;
  g.fillText(title, width - g.measureText(title).width - 20, height - 16);

  return canvas.toDataURL('image/png');
}
