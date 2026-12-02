import { Component, inject, signal } from '@angular/core';
import { Router, RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { AuthStore } from './core/auth';

@Component({
  selector: 'app-root',
  imports: [RouterOutlet, RouterLink, RouterLinkActive],
  templateUrl: './app.html',
  styleUrl: './app.css',
})
export class App {
  protected readonly auth = inject(AuthStore);
  private readonly router = inject(Router);

  // On phones the navigation is a drawer. On desktop this flag is not used.
  readonly navOpen = signal(false);

  signOut(): void {
    this.auth.signOut();
    this.router.navigateByUrl('/login');
  }
}
